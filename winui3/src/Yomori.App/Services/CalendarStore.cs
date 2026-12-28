// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using Yomori.Models;

namespace Yomori.Services;

public sealed class CalendarStore
{
    private const int LockTimeoutMilliseconds = 5000;

    private readonly string _path;
    private readonly string _lockPath;

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public CalendarStore(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("编排配置路径不能为空。", nameof(path));
        _path = Path.GetFullPath(path);
        _lockPath = _path + ".lock";
    }

    public CalendarDocument Read()
    {
        if (!File.Exists(_path)) return new CalendarDocument();
        using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var data = JsonSerializer.Deserialize<CalendarDocument>(stream, ReadOptions)
            ?? throw new InvalidDataException("无法识别编排配置 V2；未覆盖原文件。");
        data.Normalize();
        return data;
    }

    public bool Save(CalendarDocument doc, long expectedRevision)
        => SaveCore(doc, expectedRevision, allowLegacyRunImport: false);

    public bool SaveImport(CalendarDocument doc, long expectedRevision)
        => SaveCore(doc, expectedRevision, allowLegacyRunImport: true);

    private bool SaveCore(CalendarDocument doc, long expectedRevision, bool allowLegacyRunImport)
    {
        if (doc is null) throw new ArgumentNullException(nameof(doc));
        var incoming = doc.Copy();
        incoming.Normalize();

        using var held = AcquireLock();
        var current = Read();
        if (current.Revision != expectedRevision) return false;

        var next = incoming;
        next.Revision = checked(current.Revision + 1);
        next.SchemaVersion = 2;
        next.Migrated = current.Migrated || incoming.Migrated;

        var runs = current.Runs.Select(item => item.Copy()).ToList();
        if (!current.Migrated && incoming.Migrated)
        {
            var known = new HashSet<string>(runs.Select(Key), StringComparer.OrdinalIgnoreCase);
            foreach (var imported in incoming.Runs)
            {
                if (!known.Add(Key(imported))) continue;
                runs.Add(imported.Copy());
            }
        }
        if (allowLegacyRunImport)
        {
            var legacyDays = new HashSet<string>(
                runs.Where(IsLegacyDayRun).Select(item => item.Day), StringComparer.Ordinal);
            foreach (var imported in incoming.Runs)
            {
                if (!IsLegacyDayRun(imported) || !legacyDays.Add(imported.Day)) continue;
                runs.Add(imported.Copy());
            }
        }
        next.Runs = runs;

        Write(next);
        doc.Revision = next.Revision;
        doc.Migrated = next.Migrated;
        doc.Runs = next.Runs;
        return true;
    }

    public bool TryClaim(CalendarRun run, long expectedRevision)
    {
        if (run is null) throw new ArgumentNullException(nameof(run));
        return TryClaimMany(new[] { run }, expectedRevision).Count == 1;
    }

    public List<CalendarRun> TryClaimMany(IReadOnlyList<CalendarRun> runs, long expectedRevision,
        bool allowHistoricalRepeat = false)
    {
        if (runs is null) throw new ArgumentNullException(nameof(runs));
        if (runs.Count == 0) return new List<CalendarRun>();

        var pending = new List<(CalendarRun Request, CalendarRun Candidate)>();
        foreach (var run in runs)
        {
            if (run is null) continue;
            var candidate = run.Copy();
            candidate.Normalize();
            if (!TryParseDay(candidate.Day))
                throw new ArgumentException("占用日期必须是 yyyy-MM-dd。", nameof(runs));
            if (candidate.SlotId.Length == 0)
                throw new ArgumentException("占用记录的时段 ID 不能为空。", nameof(runs));
            pending.Add((run, candidate));
        }
        if (pending.Count == 0) return new List<CalendarRun>();

        using var held = AcquireLock();
        var data = Read();
        if (data.Revision != expectedRevision) return new List<CalendarRun>();

        var claimed = new List<CalendarRun>();
        var claimedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var claimedTokens = new HashSet<string>(data.Runs.Select(run => run.Token), StringComparer.Ordinal);
        foreach (var (request, candidate) in pending)
        {
            // 日历 Token 是批次与命令回调的唯一归属，同令牌不能用于另一条占用记录。
            if (!claimedTokens.Add(candidate.Token)) continue;
            if (allowHistoricalRepeat)
            {
                var key = Key(candidate);
                if (claimedKeys.Contains(key)) continue;
                claimedKeys.Add(key);
            }
            else if (IsOccupied(data.Runs, candidate))
            {
                continue;
            }
            data.Runs.Add(candidate);
            request.Token = candidate.Token;
            claimed.Add(request);
        }

        if (claimed.Count > 0) Write(data);
        return claimed;
    }

    public bool NoteBatch(string token, string batchId, string status, bool preserveDispatchFailure = false)
    {
        using var held = AcquireLock();
        var data = Read();
        var matches = data.Runs.Where(item =>
            string.Equals(item.Token, (token ?? string.Empty).Trim(), StringComparison.Ordinal)).ToList();
        if (matches.Count == 0) throw new InvalidDataException("未找到本轮的编排占用记录。");
        if (matches.Count > 1) throw new InvalidDataException("本轮的编排占用令牌不唯一；未写入批次关联。");

        var run = matches[0];
        var incomingBatch = string.IsNullOrWhiteSpace(batchId) ? null : batchId.Trim();
        var boundBatch = string.IsNullOrWhiteSpace(run.BatchId) ? null : run.BatchId.Trim();
        var nextStatus = (status ?? string.Empty).Trim();

        // 首次非空批次绑定后，后续只接受同一批次；空批次或异批次回写视为旧回调。
        if (boundBatch is not null &&
            (incomingBatch is null || !string.Equals(boundBatch, incomingBatch, StringComparison.Ordinal)))
            return false;
        if (preserveDispatchFailure && run.Status == "dispatch_failed") return false;

        var changed = false;
        if (boundBatch is null && incomingBatch is not null)
        {
            run.BatchId = incomingBatch;
            changed = true;
        }
        if (!string.Equals(run.Status, nextStatus, StringComparison.Ordinal))
        {
            run.Status = nextStatus;
            changed = true;
        }
        if (!changed) return true;
        Write(data);
        return true;
    }

    private static bool TryParseDay(string? day) =>
        day is { Length: 10 } &&
        DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) &&
        date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) == day;

    private static string Key(CalendarRun run) =>
        (run.Day ?? string.Empty) + "\u001f" +
        (run.SlotId ?? string.Empty) + "\u001f" +
        (run.ChannelId ?? string.Empty);

    private static bool IsLegacyDayRun(CalendarRun run) =>
        run.SlotId == "*" && run.ChannelId == "*";

    internal static bool IsOccupied(IEnumerable<CalendarRun> existingRuns, CalendarRun candidate)
    {
        foreach (var existing in existingRuns)
        {
            if (!string.Equals(existing.Day, candidate.Day, StringComparison.Ordinal)) continue;
            if (existing.SlotId == "*" || existing.ChannelId == "*" ||
                candidate.SlotId == "*" || candidate.ChannelId == "*")
                return true;
            if (string.Equals(existing.SlotId, candidate.SlotId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(existing.ChannelId, candidate.ChannelId, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private FileStream AcquireLock()
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var deadline = Environment.TickCount64 + LockTimeoutMilliseconds;
        var reported = false;
        while (true)
        {
            try
            {
                return new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException error) when (Environment.TickCount64 < deadline)
            {
                // Brief contention is expected. Report a sustained wait once, not every retry.
                if (!reported && deadline - Environment.TickCount64 < LockTimeoutMilliseconds - 1000)
                {
                    reported = true;
                    FailureLog.Write("calendar-store.lock-wait", error, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                }
                Thread.Sleep(10);
            }
        }
    }

    private void Write(CalendarDocument data)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, data, WriteOptions);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, _path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            catch (Exception cleanupError)
            {
                FailureLog.Write("calendar-store.temp-cleanup", cleanupError, level: FailureLog.Level.Warning);
            }
        }
    }
}
