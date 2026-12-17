using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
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
            try
            {
                var queued = dispatcher?.TryEnqueue(() =>
                {
                    if (ReferenceEquals(_current, this) && config.TelemetryUploadEnabled) config.TelemetryScriptLogStatus = text;
                });
                if (queued != true && !_dailyStop.IsCancellationRequested)
                    FailureLog.Write("telemetry.daily.status-rejected", level: FailureLog.Level.Warning, localOnly: true);
            }
            catch (Exception error)
            {
                FailureLog.Write("telemetry.daily.status-enqueue", error, level: FailureLog.Level.Warning, localOnly: true);
            }
        }
        _dailyTask = Task.Run(() => RunDailyUploadAsync(sources, ShowStatus));
    }

    private async Task RunDailyUploadAsync(TelemetryScriptLogs.Source[] sources, Action<string> showStatus)
    {
        var cancel = _dailyStop.Token;
        var diagnostics = new TelemetryDiagnostics();
        try
        {
            cancel.ThrowIfCancellationRequested();
            var batch = LoadDailyBatch(diagnostics);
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
                var statsDone = await TryUploadEventsAsync(batch, diagnostics, cancel).ConfigureAwait(false);
                diagnostics.Flush();
                var logsDone = await TryUploadAttachmentsAsync(batch, sources, showStatus, diagnostics, cancel).ConfigureAwait(false);
                diagnostics.Flush();
                if (statsDone && logsDone) break;
                if (attempt < 2) await Task.Delay(TimeSpan.FromSeconds(20 * (attempt + 1)), cancel).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.telemetry-service-dail.run-daily-upload-as.4dc6cbae", handledRoute: true);
        }
        catch (Exception error)
        {
            FailureLog.Write("telemetry.daily", correlation: diagnostics.TraceId,
                code: error.HResult, level: FailureLog.Level.Warning);
            showStatus("每日上报未准备完成，今天再次启动时会重试。");
        }
        finally { diagnostics.Flush(); }
    }

    private static DailyBatch? ReadDailyBatch(string path, string? traceId = null)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var saved = JsonSerializer.Deserialize<DailyBatch>(File.ReadAllText(path), JsonOptions);
            if (Guid.TryParseExact(saved?.Id, "N", out _)) return saved;
            FailureLog.Write("telemetry.daily.invalid-state", correlation: traceId, level: FailureLog.Level.Warning, localOnly: true);
        }
        catch (JsonException error)
        {
            FailureLog.Write("telemetry.daily.read-state", error, traceId, level: FailureLog.Level.Warning, localOnly: true);
        }
        return null;
    }

    private DailyBatch LoadDailyBatch(TelemetryDiagnostics diagnostics)
    {
        var saved = ReadDailyBatch(DailyPath, diagnostics.TraceId);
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
                foreach (var item in diagnostics.ReadEvents(ReadQueue())) batch.EventIds.Add(item.Id);
        }
        SaveDaily(batch);
        return batch;
    }

    private async Task<bool> TryUploadEventsAsync(DailyBatch batch, TelemetryDiagnostics diagnostics, CancellationToken cancel)
    {
        if (batch.EventIds.Count == 0) return true;
        try
        {
            List<(string Id, string Json)> events = [];
            lock (Gate)
            {
                foreach (var (id, item) in diagnostics.ReadEvents(ReadQueue()))
                {
                    if (!batch.EventIds.Contains(id)) continue;
                    item["batch_id"] = batch.Id;
                    events.Add((id, item.ToJsonString(JsonOptions)));
                }
            }
            foreach (var block in SplitEvents(events, diagnostics))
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
                if (!response.IsSuccessStatusCode)
                {
                    diagnostics.Count("telemetry.daily.events-http", (int)response.StatusCode);
                    return false;
                }
                using var ack = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
                if (!diagnostics.CheckEventReceipt(ack.RootElement, block.Count)) return false;
                lock (Gate)
                {
                    cancel.ThrowIfCancellationRequested();
                    var ids = block.Select(item => item.Id).ToHashSet();
                    var keep = ReadQueue().Where(line =>
                        TelemetryDiagnostics.ParseEvent(line)?["event_id"]?.GetValue<string>() is not { } id || !ids.Contains(id)).ToArray();
                    WriteAtomic(QueuePath, keep.Length == 0 ? string.Empty : string.Join('\n', keep) + "\n");
                    batch.EventIds.ExceptWith(ids);
                    SaveDaily(batch);
                }
            }
            batch.EventIds.Clear(); // Rows evicted by the existing queue limit or an interrupted acknowledged write.
            SaveDaily(batch);
            return true;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.telemetry-service-dail.try-upload-events-a.44717ec1", handledRoute: true);
            throw;
        }
        catch (Exception error)
        {
            FailureLog.Write("telemetry.daily.events", correlation: diagnostics.TraceId,
                code: error.HResult, level: FailureLog.Level.Warning);
            return false;
        }
    }

    private async Task<bool> TryUploadAttachmentsAsync(DailyBatch batch, TelemetryScriptLogs.Source[] sources,
        Action<string> showStatus, TelemetryDiagnostics diagnostics, CancellationToken cancel)
    {
        try
        {
            cancel.ThrowIfCancellationRequested();
            if (!batch.AttachmentsPrepared)
            {
                ClearAttachmentFiles();
                batch.Pending = TelemetryScriptLogs.Build(AttachmentDirectory, sources, batch.Day.AddDays(-1),
                    diagnostics, cancel, out var skipped).ToList();
                diagnostics.Flush();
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
                var exists = File.Exists(path);
                if (!exists || new FileInfo(path).Length != part.Bytes)
                {
                    diagnostics.Count(exists ? "telemetry.daily.attachment-size" : "telemetry.daily.attachment-missing");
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
                        diagnostics.Count("telemetry.daily.attachment-refused", (int)response.StatusCode);
                        FinishPart(batch, part, path, diagnostics, uploaded: false);
                        continue;
                    }
                    diagnostics.Count("telemetry.daily.attachment-http", (int)response.StatusCode);
                    showStatus($"{batch.Day:yyyy-MM-dd} · 有 {batch.Pending.Count} 份待上报（HTTP {(int)response.StatusCode}）");
                    return false;
                }
                using var receipt = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
                if (!diagnostics.CheckAttachmentReceipt(receipt.RootElement, part.Id, part.Bytes, part.Sha256)) return false;
                request.Content.Dispose();
                FinishPart(batch, part, path, diagnostics, uploaded: true);
            }
            var summary = batch.Uploaded == 0 && batch.Skipped == 0
                ? "未找到匹配的脚本原始日志 · 已上报 0 份"
                : $"{DescribeReceipts(batch)}，跳过 {batch.Skipped} 项";
            showStatus($"{batch.Day:yyyy-MM-dd} · {summary}");
            return true;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.telemetry-service-dail.try-upload-attachme.2e2be10f", handledRoute: true);
            throw;
        }
        catch (Exception error)
        {
            FailureLog.Write("telemetry.daily.script-logs", correlation: diagnostics.TraceId,
                code: error.HResult, level: FailureLog.Level.Warning);
            showStatus($"{batch.Day:yyyy-MM-dd} · 脚本日志上报失败，今天再次启动时会重试。");
            return false;
        }
    }

    private void FinishPart(DailyBatch batch, TelemetryScriptLogs.Part part, string path,
        TelemetryDiagnostics diagnostics, bool uploaded)
    {
        batch.Pending.Remove(part);
        if (uploaded) { batch.Uploaded++; batch.LastReceipt = part.Id; }
        else batch.Skipped++;
        SaveDaily(batch);
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.telemetry-service-dail.finish-part.00964716", handledRoute: true);
            diagnostics.Count("telemetry.daily.attachment-delete", error.HResult);
        }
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

    private static IEnumerable<List<(string Id, string Json)>> SplitEvents(List<(string Id, string Json)> events,
        TelemetryDiagnostics diagnostics)
    {
        List<(string Id, string Json)> block = [];
        var size = 2;
        foreach (var item in events)
        {
            var bytes = Encoding.UTF8.GetByteCount(item.Json) + 1;
            if (bytes + 2 > 64 * 1024)
            {
                diagnostics.Count("telemetry.queue.oversized");
                continue;
            }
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
