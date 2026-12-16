using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class TelemetryService
{
    private static readonly DateOnly StartupDay = DateOnly.FromDateTime(DateTime.Now);
    // Keep the client connected for the origin's full fifteen-minute streaming window.
    private static readonly TimeSpan AttachmentTimeout = TimeSpan.FromMinutes(16);
    private readonly CancellationTokenSource _dailyStop = new();
    private FileStream? _owner;
    private Task? _dailyTask;

    private string DailyPath => Path.Combine(_dir, "daily.json");
    private static string AttachmentDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Yomori", "pending-script-logs");

    private sealed class DailyBatch
    {
        public DateOnly Day { get; init; }
        public string Id { get; init; } = string.Empty;
        public HashSet<string> EventIds { get; init; } = [];
        public bool AttachmentsPrepared { get; set; }
        public bool Suppressed { get; set; }
        public List<TelemetryScriptLogs.Part> Pending { get; set; } = [];
        public int Uploaded { get; set; }
        public int Skipped { get; set; }
        public string? LastReceipt { get; set; }
    }

    private void StartDailyUpload(AppConfig config)
    {
        var sources = TelemetryScriptLogs.CaptureSources(config);
        var dispatcher = App.MainWindow?.DispatcherQueue;
        void ShowStatus(string text)
        {
            dispatcher?.TryEnqueue(() =>
            {
                if (ReferenceEquals(_current, this) && config.TelemetryUploadEnabled) config.TelemetryScriptLogStatus = text;
            });
        }
        _dailyTask = Task.Run(() => RunDailyUploadAsync(sources, ShowStatus));
    }

    private async Task RunDailyUploadAsync(TelemetryScriptLogs.Source[] sources, Action<string> showStatus)
    {
        var cancel = _dailyStop.Token;
        try
        {
            cancel.ThrowIfCancellationRequested();
            var batch = LoadDailyBatch();
            if (batch.Suppressed)
            {
                showStatus($"{batch.Day:yyyy-MM-dd} · 今日不再上报日志 · {DescribeReceipts(batch)}");
                return;
            }
            showStatus($"{batch.Day:yyyy-MM-dd} · 正在准备每日上报");

            // Both uploads use the same durable date and ID. A failure on either side leaves the other runnable.
            for (var attempt = 0; attempt < 3; attempt++)
            {
                cancel.ThrowIfCancellationRequested();
                var statsDone = await TryUploadEventsAsync(batch, cancel).ConfigureAwait(false);
                var logsDone = await TryUploadAttachmentsAsync(batch, sources, showStatus, cancel).ConfigureAwait(false);
                if (statsDone && logsDone) break;
                if (attempt < 2) await Task.Delay(TimeSpan.FromSeconds(20 * (attempt + 1)), cancel).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception error)
        {
            FailureLog.Write("telemetry.daily", code: error.HResult, level: FailureLog.Level.Warning);
            showStatus("每日上报未准备完成，今天再次启动时会重试。");
        }
    }

    private static DailyBatch? ReadDailyBatch(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var saved = JsonSerializer.Deserialize<DailyBatch>(File.ReadAllText(path), JsonOptions);
            return Guid.TryParseExact(saved?.Id, "N", out _) ? saved : null;
        }
        catch (JsonException) { return null; }
    }

    private DailyBatch LoadDailyBatch()
    {
        var saved = ReadDailyBatch(DailyPath);
        if (saved?.Day == StartupDay) return saved;
        ClearAttachmentFiles();
        var batch = new DailyBatch
        {
            Day = StartupDay,
            Id = Guid.NewGuid().ToString("N"),
        };
        lock (Gate)
        {
            var sentThisDay = saved is null && DateTimeOffset.TryParse(_state.LastUploadAt, out var last) &&
                DateOnly.FromDateTime(last.LocalDateTime) == StartupDay;
            if (!sentThisDay)
                foreach (var line in ReadQueue())
                    if (ParseEvent(line)?["event_id"]?.GetValue<string>() is { } id) batch.EventIds.Add(id);
        }
        SaveDaily(batch);
        return batch;
    }

    private async Task<bool> TryUploadEventsAsync(DailyBatch batch, CancellationToken cancel)
    {
        if (batch.EventIds.Count == 0) return true;
        try
        {
            List<(string Id, string Json)> events = [];
            lock (Gate)
            {
                foreach (var line in ReadQueue())
                {
                    var item = ParseEvent(line);
                    if (item?["event_id"]?.GetValue<string>() is not { } id || !batch.EventIds.Contains(id)) continue;
                    item["batch_id"] = batch.Id;
                    events.Add((id, item.ToJsonString(JsonOptions)));
                }
            }
            foreach (var block in SplitEvents(events))
            {
                cancel.ThrowIfCancellationRequested();
                using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
                {
                    Content = new StringContent("[" + string.Join(",", block.Select(item => item.Json)) + "]",
                        Encoding.UTF8, "application/json"),
                };
                ApplyAppKey(request);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                using var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return false;
                using var ack = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
                var root = ack.RootElement;
                var consumed = root.GetProperty("accepted").GetInt32() + root.GetProperty("duplicate").GetInt32()
                    + root.GetProperty("rejected").GetInt32();
                if (consumed != block.Count) return false;
                lock (Gate)
                {
                    cancel.ThrowIfCancellationRequested();
                    var ids = block.Select(item => item.Id).ToHashSet();
                    var keep = ReadQueue().Where(line => ParseEvent(line)?["event_id"]?.GetValue<string>() is not { } id ||
                        !ids.Contains(id)).ToArray();
                    WriteAtomic(QueuePath, keep.Length == 0 ? string.Empty : string.Join('\n', keep) + "\n");
                    batch.EventIds.ExceptWith(ids);
                    SaveDaily(batch);
                }
            }
            batch.EventIds.Clear(); // Rows evicted by the existing queue limit or an interrupted acknowledged write.
            SaveDaily(batch);
            return true;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            FailureLog.Write("telemetry.daily.events", code: error.HResult, level: FailureLog.Level.Warning);
            return false;
        }
    }

    private async Task<bool> TryUploadAttachmentsAsync(DailyBatch batch, TelemetryScriptLogs.Source[] sources,
        Action<string> showStatus, CancellationToken cancel)
    {
        try
        {
            cancel.ThrowIfCancellationRequested();
            if (!batch.AttachmentsPrepared)
            {
                ClearAttachmentFiles();
                batch.Pending = TelemetryScriptLogs.Build(AttachmentDirectory, sources, batch.Day.AddDays(-1), cancel,
                    out var skipped).ToList();
                batch.Skipped = skipped;
                batch.AttachmentsPrepared = true;
                SaveDaily(batch);
            }

            var endpoint = new Uri(new Uri(_endpoint), "/v1/script-log-reports");
            foreach (var part in batch.Pending.ToArray())
            {
                cancel.ThrowIfCancellationRequested();
                if (!Guid.TryParseExact(part.Id, "N", out _)) throw new IOException("Invalid stored report ID");
                var path = Path.Combine(AttachmentDirectory, part.Id + ".zip");
                if (!File.Exists(path) || new FileInfo(path).Length != part.Bytes)
                {
                    batch.Skipped++;
                    batch.Pending.Remove(part);
                    SaveDaily(batch);
                    continue;
                }
                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = new StreamContent(new FileStream(path, FileMode.Open, FileAccess.Read,
                        FileShare.Read | FileShare.Delete)),
                };
                request.Content.Headers.ContentType = new("application/zip");
                request.Content.Headers.ContentLength = part.Bytes;
                ApplyAppKey(request);
                request.Headers.Add("X-Report-Id", part.Id);
                request.Headers.Add("X-Batch-Id", batch.Id);
                request.Headers.Add("X-Install-Id", _installId);
                request.Headers.Add("X-Report-Day", batch.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                request.Headers.Add("X-Client-Version", _clientVersion());
                request.Headers.Add("X-Report-Part", part.Number.ToString(CultureInfo.InvariantCulture));
                request.Headers.Add("X-Content-SHA256", part.Sha256);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                timeout.CancelAfter(AttachmentTimeout);
                using var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    if ((int)response.StatusCode is 400 or 410 or 413 or 422)
                    {
                        FinishPart(batch, part, path, uploaded: false);
                        continue;
                    }
                    showStatus($"{batch.Day:yyyy-MM-dd} · 有 {batch.Pending.Count} 份待上报（HTTP {(int)response.StatusCode}）");
                    return false;
                }
                using var receipt = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
                var root = receipt.RootElement;
                if (root.GetProperty("report_id").GetString() != part.Id || root.GetProperty("bytes").GetInt64() != part.Bytes ||
                    root.GetProperty("sha256").GetString() != part.Sha256) return false;
                request.Content.Dispose();
                FinishPart(batch, part, path, uploaded: true);
            }
            var summary = batch.Uploaded == 0 && batch.Skipped == 0
                ? "未找到匹配的脚本原始日志 · 已上报 0 份"
                : $"{DescribeReceipts(batch)}，跳过 {batch.Skipped} 项";
            showStatus($"{batch.Day:yyyy-MM-dd} · {summary}");
            return true;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            FailureLog.Write("telemetry.daily.script-logs", code: error.HResult, level: FailureLog.Level.Warning);
            showStatus($"{batch.Day:yyyy-MM-dd} · 脚本日志上报失败，今天再次启动时会重试。");
            return false;
        }
    }

    private void FinishPart(DailyBatch batch, TelemetryScriptLogs.Part part, string path, bool uploaded)
    {
        batch.Pending.Remove(part);
        if (uploaded) { batch.Uploaded++; batch.LastReceipt = part.Id; }
        else batch.Skipped++;
        SaveDaily(batch);
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string DescribeReceipts(DailyBatch batch) => batch.LastReceipt is null
        ? $"已上报 {batch.Uploaded} 份"
        : $"已上报 {batch.Uploaded} 份 · 最近回执 {batch.LastReceipt}";

    private static void DiscardInactiveUploads(DateOnly? suppressDay)
    {
        var directory = TelemetryDir;
        try
        {
            if (!Directory.Exists(directory))
            {
                ClearAttachmentFiles();
                return;
            }
            using var owner = new FileStream(Path.Combine(directory, "owner.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
            DiscardPendingUploads(directory, suppressDay);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            FailureLog.Write("telemetry.daily.cleanup-owner", code: error.HResult, level: FailureLog.Level.Warning);
        }
    }

    private static void DiscardPendingUploads(string directory, DateOnly? suppressDay)
    {
        try
        {
            File.Delete(Path.Combine(directory, "queue.ndjson"));
            var dailyPath = Path.Combine(directory, "daily.json");
            var batch = ReadDailyBatch(dailyPath);
            if (suppressDay is { } day && batch?.Day != day)
                batch = new DailyBatch { Day = day, Id = Guid.NewGuid().ToString("N") };
            if (batch is { Suppressed: false })
            {
                batch.Suppressed = true;
                batch.EventIds.Clear();
                batch.Pending.Clear();
                WriteAtomic(dailyPath, JsonSerializer.Serialize(batch, JsonOptions));
            }
            var statePath = Path.Combine(directory, "state.json");
            if (File.Exists(statePath) && JsonSerializer.Deserialize<TelemetryState>(File.ReadAllText(statePath), JsonOptions) is { } state)
            {
                state.ActiveSession = null;
                state.Pages = null;
                state.TaskRuns = 0;
                state.RdpConnects = 0;
                state.CrashCounts = null;
                state.FailureCounts = null;
                state.FailureCodes = null;
                WriteAtomic(statePath, JsonSerializer.Serialize(state, JsonOptions));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            FailureLog.Write("telemetry.daily.discard", code: error.HResult, level: FailureLog.Level.Warning);
        }
        finally
        {
            ClearAttachmentFiles();
        }
    }

    private static void ClearAttachmentFiles()
    {
        try
        {
            var directory = AttachmentDirectory;
            if (!Directory.Exists(directory) || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return;
            foreach (var path in Directory.EnumerateFiles(directory))
            {
                var name = Path.GetFileName(path);
                if (name.StartsWith("source-", StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.Ordinal) ||
                    name.EndsWith(".zip", StringComparison.Ordinal) && Guid.TryParseExact(name[..^4], "N", out _))
                    File.Delete(path);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            FailureLog.Write("telemetry.daily.cleanup", code: error.HResult, level: FailureLog.Level.Warning);
        }
    }

    private void SaveDaily(DailyBatch batch) => WriteAtomic(DailyPath, JsonSerializer.Serialize(batch, JsonOptions));
    private string[] ReadQueue() => File.Exists(QueuePath) ? File.ReadAllLines(QueuePath) : [];

    private static JsonObject? ParseEvent(string line)
    {
        try { return JsonNode.Parse(line) as JsonObject; }
        catch (JsonException) { return null; }
    }

    private static IEnumerable<List<(string Id, string Json)>> SplitEvents(List<(string Id, string Json)> events)
    {
        List<(string Id, string Json)> block = [];
        var size = 2;
        foreach (var item in events)
        {
            var bytes = Encoding.UTF8.GetByteCount(item.Json) + 1;
            if (bytes + 2 > 64 * 1024) continue;
            if (block.Count >= 50 || size + bytes > 64 * 1024)
            {
                yield return block;
                block = [];
                size = 2;
            }
            block.Add(item);
            size += bytes;
        }
        if (block.Count > 0) yield return block;
    }
}
