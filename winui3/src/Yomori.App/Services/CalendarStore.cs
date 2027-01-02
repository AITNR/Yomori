// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using Yomori.Domain.Calendar;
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

    internal bool SaveGuarded(CalendarDocument doc, long expectedRevision, Func<bool> stillCurrent)
        => SaveCore(doc, expectedRevision, allowLegacyRunImport: false, sourceStillCurrent: stillCurrent,
            beforeReplace: stillCurrent);

    public bool SaveImport(CalendarDocument doc, long expectedRevision)
        => SaveCore(doc, expectedRevision, allowLegacyRunImport: true);

    internal bool SaveGuardedImport(CalendarDocument doc, long expectedRevision, Func<bool> sourceStillCurrent) =>
        SaveCore(doc, expectedRevision, allowLegacyRunImport: true, sourceStillCurrent: sourceStillCurrent);

    private bool SaveCore(CalendarDocument doc, long expectedRevision, bool allowLegacyRunImport,
        Func<bool>? sourceStillCurrent = null, Func<bool>? beforeReplace = null)
    {
        if (doc is null) throw new ArgumentNullException(nameof(doc));
        var incoming = doc.Copy();
        incoming.Normalize();

        using var held = AcquireLock();
        var current = Read();
        if (current.Revision != expectedRevision) return false;
        if (sourceStillCurrent?.Invoke() == false) return false;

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

        if (sourceStillCurrent?.Invoke() == false) return false;
        if (!Write(next, beforeReplace)) return false;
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
        bool allowHistoricalRepeat = false, bool requireAll = false, Action<CalendarDocument>? validateCurrent = null)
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
        validateCurrent?.Invoke(data);

        // The file lock/revision is the host transaction. The Core planner receives only
        // identity copies; return the original accepted requests, not normalized file objects.
        var decisions = CalendarRunRules.PlanStoredClaims(data.Runs.Select(ToStoredRun).ToArray(),
            pending.Select(item => ToStoredRun(item.Candidate)).ToArray(), allowHistoricalRepeat);
        if (requireAll && (pending.Count != runs.Count || decisions.Any(d => !d.Accepted))) return [];
        var claimed = new List<CalendarRun>();
        for (var index = 0; index < pending.Count; index++)
        {
            if (!decisions[index].Accepted) continue;
            var (request, candidate) = pending[index];
            data.Runs.Add(candidate);
            request.Token = candidate.Token;
            claimed.Add(request);
        }

        if (claimed.Count > 0) Write(data);
        return claimed;
    }

    // Only the owner of a launch rejected synchronously before dispatch may undo its exact claims.
    // Never infer ownership by date or queue, and never change a partial or ambiguous set.
    internal bool ReleaseBeforeDispatch(long revision, string day, string slot, string batch,
        IReadOnlyDictionary<string, string> claims, bool bound)
    {
        if (claims.Count == 0 || !TryParseDay(day) || string.IsNullOrEmpty(slot) ||
            !Guid.TryParseExact(batch, "N", out var id) || id == Guid.Empty ||
            claims.Any(c => !Guid.TryParseExact(c.Key, "N", out var token) || token == Guid.Empty) ||
            claims.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count() != claims.Count) return false;
        using var held = AcquireLock();
        var doc = Read();
        if (doc.Revision != revision) return false;
        var matches = doc.Runs.Where(r => claims.ContainsKey(r.Token) || r.BatchId == batch).ToList();
        if (matches.Count != claims.Count || matches.Select(r => r.Token).Distinct(StringComparer.Ordinal).Count() != claims.Count ||
            matches.Any(r => r.Day != day || r.SlotId != slot || !claims.TryGetValue(r.Token, out var channel) ||
                r.ChannelId != channel || r.BatchId != (bound ? batch : null) || r.Status != (bound ? "dispatched" : "claimed")))
            return false;
        doc.Runs.RemoveAll(r => claims.ContainsKey(r.Token));
        Write(doc);
        return true;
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
        var decision = CalendarRunRules.DecideBatchBinding(
            new CalendarRunBatchState(run.BatchId, run.Status), batchId, status, preserveDispatchFailure);
        if (!decision.Accepted) return false;
        if (!decision.ShouldWrite) return true;
        run.BatchId = decision.State.BatchId;
        run.Status = decision.State.Status;
        Write(data);
        return true;
    }

    private static bool TryParseDay(string? day) =>
        day is { Length: 10 } &&
        DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) &&
        date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) == day;

    private static CalendarStoredRun ToStoredRun(CalendarRun run) =>
        new(run.Day, run.SlotId, run.ChannelId, run.Token);

    private static string Key(CalendarRun run) => ToStoredRun(run).Key;

    private static bool IsLegacyDayRun(CalendarRun run) =>
        run.SlotId == "*" && run.ChannelId == "*";

    internal static bool IsOccupied(IEnumerable<CalendarRun> existingRuns, CalendarRun candidate) =>
        CalendarRunRules.IsStoredOccupied(existingRuns.Select(ToStoredRun), ToStoredRun(candidate));

    internal FileStream HoldTransactionLock() => AcquireLock(allowPending: true);

    private FileStream AcquireLock(bool allowPending = false)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var deadline = Environment.TickCount64 + LockTimeoutMilliseconds;
        var reported = false;
        while (true)
        {
            try
            {
                var held = new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                if (!allowPending && File.Exists(Path.Combine(Path.GetDirectoryName(_path)!, "backups", "channel-removal", "pending.json")))
                {
                    held.Dispose();
                    throw new InvalidOperationException("通道变更待恢复；暂不写入编排。");
                }
                return held;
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

    private bool Write(CalendarDocument data, Func<bool>? beforeReplace = null)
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
            if (beforeReplace?.Invoke() == false) return false;
            File.Move(temp, _path, overwrite: true);
            return true;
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
