// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>
/// 使用数据遥测（见 PRIVACY.md 和 llmdoc/application/onboarding.mdx）。
///
/// <para>只在主控端运行。代理模式、自检会话完全不上报也不写文件。
/// 所有入口包 try/catch，遥测自身失败不得影响主程序。</para>
/// </summary>
public sealed partial class TelemetryService
{
    /// <summary>上报端点。部署 Worker 后替换为真实自定义子域。</summary>
    public const string DefaultEndpoint = "https://t.aitnr.top/v1/events";

    /// <summary>请求头 X-App-Key，需与 Worker 的 APP_KEY 一致（计划书 §6.3）。</summary>
    public const string AppKeyHeader = "X-App-Key";

    public const int SchemaVersion = 1;
    public const int MaxQueueLines = 2000;
    public const long MaxQueueBytes = 5 * 1024 * 1024;
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromMinutes(5);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly object Gate = new();
    private static TelemetryService? _current;
    private static Task _stopping = Task.CompletedTask;
    private static int _stopVersion;

    private readonly string _dir;
    private readonly string _endpoint;
    private readonly HttpClient _http;
    private readonly Func<string> _clientVersion;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _heartbeatTimer;
    private TelemetryState _state = new();
    private string _installId = string.Empty;

    private TelemetryService(string dir, string endpoint, Func<string> clientVersion)
    {
        _dir = dir;
        _endpoint = endpoint;
        _clientVersion = clientVersion;
        _http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>单入口判断：代理模式/自检会话不得启动遥测（计划书 §2.2）。</summary>
    public static bool ShouldRun() => !AppPaths.AgentMode && Program.EmbedVmArgs is null;

    public static string TelemetryDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Yomori", "telemetry");

    public static TelemetryService? Current => _current;

    private const int MaxCrashKeys = 50;
    private const int MaxFailureKeys = 200;

    /// <summary>记录一次崩溃/异常退出（计划书 崩溃与失败操作统计采集计划书 §3.1）。</summary>
    public static void RecordCrash(string kind, string? exceptionType = null, string? module = null)
    {
        try
        {
            _current?.RecordCrashCore(kind, exceptionType, module);
        }
        catch (Exception error)
        {
            FailureLog.Write("telemetry.record-crash", error, level: FailureLog.Level.Warning, localOnly: true);
        }
    }

    /// <summary>记录一次失败操作，只保留 operation、级别与错误码，不保留消息。</summary>
    internal static void RecordFailure(string operation, FailureLog.Level level, int? code = null)
    {
        try
        {
            _current?.RecordFailureCore(operation, level, code);
        }
        catch (Exception error)
        {
            FailureLog.Write("telemetry.record-failure", error, level: FailureLog.Level.Warning, localOnly: true);
        }
    }

    /// <summary>页面访问计数（计划书 §3.4），只记本地，随退出汇总上报。</summary>
    public static void RecordPage(string tag)
    {
        try
        {
            _current?.RecordPageCore(tag);
        }
        catch (Exception error)
        {
            FailureLog.Write("telemetry.record-page", error, level: FailureLog.Level.Warning, localOnly: true);
        }
    }

    public static void RecordRdpConnect()
    {
        try
        {
            _current?.RecordRdpConnectCore();
        }
        catch (Exception error)
        {
            FailureLog.Write("telemetry.record-connect", error, level: FailureLog.Level.Warning, localOnly: true);
        }
    }

    /// <summary>主控端会话启动后调用。有效配置开启时启动上报服务。</summary>
    public static void Start(AppConfig config, string? endpoint = null, bool uploadOnStartup = true)
    {
        if (!ShouldRun()) return;
        if (!config.TelemetryUploadEnabled)
        {
            if (uploadOnStartup && config.TelemetryUploadChoice == false) Stop(suppressToday: false);
            return;
        }

        lock (Gate)
        {
            if (_current is not null)
            {
                return;
            }
            if (!_stopping.IsCompleted)
            {
                var dispatcher = App.MainWindow?.DispatcherQueue;
                var version = _stopVersion;
                _ = _stopping.ContinueWith(_ =>
                {
                    try
                    {
                        var queued = dispatcher?.TryEnqueue(() =>
                        {
                            if (version == _stopVersion && config.TelemetryUploadEnabled)
                                Start(config, endpoint, uploadOnStartup);
                        });
                        if (queued != true && version == _stopVersion)
                            FailureLog.Write("telemetry.restart-rejected", level: FailureLog.Level.Warning, localOnly: true);
                    }
                    catch (Exception error)
                    {
                        FailureLog.Write("telemetry.restart-enqueue", error, level: FailureLog.Level.Warning, localOnly: true);
                    }
                }, TaskScheduler.Default);
                return;
            }

            TelemetryService? service = null;
            try
            {
                service = new TelemetryService(TelemetryDir,
                    string.IsNullOrWhiteSpace(endpoint) ? DefaultEndpoint : endpoint,
                    () => UpdateService.CurrentVersion);
                service.Initialize();
                _current = service;
                if (uploadOnStartup) service.StartDailyUpload(config);
            }
            catch (Exception error)
            {
                _current = null;
                if (service is not null) _stopping = service.StopTimers();
                FailureLog.Write("telemetry.start", code: error.HResult, level: FailureLog.Level.Warning);
                config.TelemetryScriptLogStatus = "未能启动上报服务，下次启动时会重试。";
            }
        }
    }

    /// <summary>开关关闭时停止心跳并清空待发队列，保留安装标识。</summary>
    public static void Stop() => Stop(suppressToday: true);

    private static void Stop(bool suppressToday)
    {
        if (!ShouldRun()) return;
        lock (Gate)
        {
            _stopVersion++;
            DateOnly? day = suppressToday ? DateOnly.FromDateTime(DateTime.Now) : null;
            var service = _current;
            _current = null;
            if (service is not null)
            {
                _stopping = service.StopTimers(discardPending: true, suppressDay: day);
            }
            else
            {
                _stopping = _stopping.ContinueWith(_ => DiscardInactiveUploads(day), TaskScheduler.Default);
            }
        }
    }

    /// <summary>退出时收尾会话并入队，不触发上报。</summary>
    public static void FinalizeSession()
    {
        lock (Gate)
        {
            try
            {
                _current?.FinalizeCore();
            }
            catch (Exception error)
            {
                FailureLog.Write("telemetry.finalize", error, level: FailureLog.Level.Warning, localOnly: true);
            }
        }
    }

    private void Initialize()
    {
        FailureLog.FailureObserver = (operation, level, code) => RecordFailure(operation, level, code);
        CrashLog.CrashObserver = (kind, type, module) => RecordCrash(kind, type, module);
        Directory.CreateDirectory(_dir);
        _owner = new FileStream(Path.Combine(_dir, "owner.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        _installId = LoadOrCreateInstallId();
        _state = LoadState();
        if (string.IsNullOrEmpty(_state.InstallId))
        {
            _state.InstallId = _installId;
        }

        // 上次异常退出：按最后一次心跳补记时长
        if (_state.ActiveSession is { } active)
        {
            var duration = (long)Math.Max(0, (ParseUtc(active.LastBeatAt) - ParseUtc(active.StartedAt)).TotalSeconds);
            _state.TotalSeconds += Math.Max(0, duration - active.AccumulatedSeconds);
            _state.TotalSessions++;
            EnqueueSessionEvent(active.StartedAt, active.LastBeatAt, duration, abnormalClose: true);
            RecordCrashCore("abnormal_exit", null, null);
            _state.ActiveSession = null;
        }

        if (string.IsNullOrEmpty(_state.FirstSeen))
        {
            _state.FirstSeen = UtcNow();
        }

        var today = UtcNow()[..10];
        if (_state.LastActiveDay != today)
        {
            _state.LastActiveDay = today;
            _state.TotalDays++;
        }

        _state.ActiveSession = new TelemetryActiveSession
        {
            Sid = Guid.NewGuid().ToString("N"),
            StartedAt = UtcNow(),
            LastBeatAt = UtcNow(),
            AccumulatedSeconds = 0,
        };
        EnqueueProfileEvent();
        SaveState();
        StartHeartbeat();
    }

    private void StartHeartbeat()
    {
        var queue = App.MainWindow?.DispatcherQueue;
        if (queue is null)
        {
            FailureLog.Write("telemetry.heartbeat-unavailable", level: FailureLog.Level.Warning, localOnly: true);
            return;
        }

        _heartbeatTimer = queue.CreateTimer();
        _heartbeatTimer.Interval = HeartbeatInterval;
        _heartbeatTimer.IsRepeating = true;
        _heartbeatTimer.Tick += (_, _) => Beat();
        _heartbeatTimer.Start();
    }

    /// <summary>5 分钟心跳：刷新 last_beat_at 并累加本地时长。</summary>
    private void Beat()
    {
        try
        {
            if (_state.ActiveSession is not { } active)
            {
                return;
            }

            var now = UtcNow();
            var last = ParseUtc(active.LastBeatAt);
            var delta = (long)Math.Max(0, (ParseUtc(now) - last).TotalSeconds);
            _state.TotalSeconds += delta;
            active.AccumulatedSeconds += delta;
            active.LastBeatAt = now;
            SaveState();
        }
        catch (Exception error)
        {
            FailureLog.Write("telemetry.heartbeat", error, level: FailureLog.Level.Warning, localOnly: true);
        }
    }

    private void FinalizeCore()
    {
        if (_state.ActiveSession is { } active)
        {
            var now = UtcNow();
            var duration = (long)Math.Max(0, (ParseUtc(now) - ParseUtc(active.StartedAt)).TotalSeconds);
            _state.TotalSeconds += Math.Max(0, duration - active.AccumulatedSeconds);
            _state.TotalSessions++;
            EnqueueSessionEvent(active.StartedAt, now, duration, abnormalClose: false);
            _state.ActiveSession = null;
        }

        EnqueueFeatureEvent();
        EnqueueCrashEvent();
        EnqueueFailureOpsEvent();
        _state.CrashCounts = null;
        _state.FailureCounts = null;
        _state.FailureCodes = null;
        SaveState();
        _ = StopTimers();
    }

    private void EnqueueProfileEvent()
    {
        var payload = SystemProfileCollector.Collect();
        Enqueue("profile", payload);
    }

    private void EnqueueSessionEvent(string startedAt, string endedAt, long durationSeconds, bool abnormalClose)
    {
        var payload = new TelemetrySessionPayload
        {
            StartedAt = startedAt,
            EndedAt = endedAt,
            DurationSeconds = durationSeconds,
            AbnormalClose = abnormalClose,
            Cumulative = new TelemetryCumulative
            {
                FirstSeen = _state.FirstSeen,
                TotalSeconds = _state.TotalSeconds,
                TotalSessions = _state.TotalSessions,
                TotalDays = _state.TotalDays,
            },
        };
        Enqueue("session", payload);
    }

    private void EnqueueFeatureEvent()
    {
        var payload = new TelemetryFeaturePayload
        {
            Pages = _state.Pages,
            TaskRuns = _state.TaskRuns,
            RdpConnects = _state.RdpConnects,
        };
        Enqueue("feature_usage", payload);
    }

    private void RecordCrashCore(string kind, string? exceptionType, string? module)
    {
        var safeType = SanitizeToken(exceptionType, 80) ?? "unknown";
        var safeModule = SanitizeModule(module);
        var key = $"{SanitizeToken(kind, 24) ?? "unknown"}|{safeType}|{safeModule}";
        _state.CrashCounts ??= new Dictionary<string, int>(StringComparer.Ordinal);
        if (_state.CrashCounts.ContainsKey(key) || _state.CrashCounts.Count < MaxCrashKeys)
        {
            _state.CrashCounts[key] = _state.CrashCounts.TryGetValue(key, out var count) ? count + 1 : 1;
        }
        else
        {
            var other = $"{SanitizeToken(kind, 24) ?? "unknown"}|other|other";
            _state.CrashCounts[other] = _state.CrashCounts.TryGetValue(other, out var n) ? n + 1 : 1;
        }
    }

    private void RecordFailureCore(string operation, FailureLog.Level level, int? code)
    {
        var safeOperation = SanitizeToken(operation, 80);
        if (safeOperation is null)
        {
            return;
        }

        var levelText = level switch
        {
            FailureLog.Level.Warning => "warning",
            FailureLog.Level.Info => "info",
            _ => "error",
        };
        var key = $"{safeOperation}|{levelText}";
        _state.FailureCounts ??= new Dictionary<string, int>(StringComparer.Ordinal);
        if (_state.FailureCounts.ContainsKey(key) || _state.FailureCounts.Count < MaxFailureKeys)
        {
            _state.FailureCounts[key] = _state.FailureCounts.TryGetValue(key, out var count) ? count + 1 : 1;
            if (code is not null)
            {
                _state.FailureCodes ??= new Dictionary<string, int>(StringComparer.Ordinal);
                _state.FailureCodes.TryAdd(key, code.Value);
            }
        }
        else
        {
            const string other = "other|error";
            _state.FailureCounts[other] = _state.FailureCounts.TryGetValue(other, out var n) ? n + 1 : 1;
        }
    }

    private void EnqueueCrashEvent()
    {
        foreach (var pair in _state.CrashCounts ?? new Dictionary<string, int>())
        {
            var parts = pair.Key.Split('|');
            if (parts.Length != 3)
            {
                continue;
            }

            var payload = new TelemetryCrashPayload
            {
                Kind = parts[0],
                ExceptionType = parts[1],
                Module = parts[2],
                Count = pair.Value,
            };
            Enqueue("crash", payload);
        }
    }

    private void EnqueueFailureOpsEvent()
    {
        var operations = new List<TelemetryFailureOperation>();
        foreach (var pair in _state.FailureCounts ?? new Dictionary<string, int>())
        {
            var parts = pair.Key.Split('|');
            if (parts.Length != 2)
            {
                continue;
            }

            _state.FailureCodes ??= new Dictionary<string, int>(StringComparer.Ordinal);
            operations.Add(new TelemetryFailureOperation
            {
                Operation = parts[0],
                Level = parts[1],
                Code = _state.FailureCodes.TryGetValue(pair.Key, out var code) ? code : null,
                Count = pair.Value,
            });
        }

        Enqueue("failure_ops", new TelemetryFailureOpsPayload { Operations = operations });
    }

    private static string? SanitizeToken(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    private static string SanitizeModule(string? module)
    {
        if (string.IsNullOrWhiteSpace(module))
        {
            return "unknown";
        }

        try
        {
            var name = Path.GetFileNameWithoutExtension(module.Trim());
            return string.IsNullOrWhiteSpace(name) ? "unknown" : SanitizeToken(name, 64) ?? "unknown";
        }
        catch (Exception error)
        {
            FailureLog.Write("telemetry.sanitize-module", error, level: FailureLog.Level.Warning, localOnly: true);
            return "unknown";
        }
    }

    private void RecordPageCore(string tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
        {
            return;
        }

        _state.Pages ??= new Dictionary<string, int>(StringComparer.Ordinal);
        _state.Pages[tag] = _state.Pages.TryGetValue(tag, out var count) ? count + 1 : 1;
    }

    private void RecordRdpConnectCore() => _state.RdpConnects++;

    private void Enqueue(string type, object payload)
    {
        var item = new TelemetryEvent
        {
            EventId = Guid.NewGuid().ToString(),
            InstallId = _installId,
            Schema = SchemaVersion,
            Type = type,
            ClientVersion = _clientVersion(),
            OccurredAt = UtcNow(),
            Payload = payload,
        };

        try
        {
            var line = JsonSerializer.Serialize(item, JsonOptions);
            var path = QueuePath;
            var lines = new List<string>();
            if (File.Exists(path))
            {
                lines.AddRange(File.ReadAllLines(path));
            }

            lines.Add(line);
            var beforeTrim = lines.Count;
            if (lines.Count > MaxQueueLines)
            {
                lines.RemoveRange(0, lines.Count - MaxQueueLines);
            }

            while (lines.Count > 0 && Encoding.UTF8.GetByteCount(string.Join("\n", lines)) > MaxQueueBytes)
            {
                lines.RemoveAt(0);
            }

            WriteAtomic(path, string.Join("\n", lines) + "\n");
            if (lines.Count < beforeTrim)
                FailureLog.Write("telemetry.queue.evicted", level: FailureLog.Level.Warning,
                    observations: beforeTrim - lines.Count, localOnly: true);
        }
        catch (Exception error)
        {
            FailureLog.Write("telemetry.queue.append", error, level: FailureLog.Level.Warning, localOnly: true);
        }
    }

    private static void ApplyAppKey(HttpRequestMessage request) =>
        request.Headers.Add(AppKeyHeader, "ef40610c9296883d4552b815efcba6e4e9d64dabd67745c0");

    private string LoadOrCreateInstallId()
    {
        var path = Path.Combine(_dir, "install.json");
        try
        {
            if (File.Exists(path))
            {
                var install = JsonSerializer.Deserialize<TelemetryInstall>(File.ReadAllText(path), JsonOptions);
                if (!string.IsNullOrWhiteSpace(install?.InstallId))
                {
                    return install.InstallId;
                }
                FailureLog.Write("telemetry.install.invalid", level: FailureLog.Level.Warning, localOnly: true);
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("telemetry.install.read", error, level: FailureLog.Level.Warning, localOnly: true);
        }

        var created = new TelemetryInstall
        {
            InstallId = Guid.NewGuid().ToString(),
            CreatedAt = UtcNow(),
        };
        WriteAtomic(path, JsonSerializer.Serialize(created, JsonOptions));
        return created.InstallId;
    }

    private TelemetryState LoadState()
    {
        var path = StatePath;
        try
        {
            if (File.Exists(path))
            {
                var state = JsonSerializer.Deserialize<TelemetryState>(File.ReadAllText(path), JsonOptions);
                if (state is not null) return state;
                FailureLog.Write("telemetry.state.invalid", level: FailureLog.Level.Warning, localOnly: true);
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("telemetry.state.read", error, level: FailureLog.Level.Warning, localOnly: true);
        }

        return new TelemetryState();
    }

    private void SaveState() => WriteAtomic(StatePath, JsonSerializer.Serialize(_state, JsonOptions));

    private static void WriteAtomic(string path, string text)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    private static DateTimeOffset ParseUtc(string? value) =>
        DateTimeOffset.TryParse(value, out var parsed) ? parsed : DateTimeOffset.UtcNow;

    private static string UtcNow() => DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");

    private string StatePath => Path.Combine(_dir, "state.json");
    private string QueuePath => Path.Combine(_dir, "queue.ndjson");

    /// <summary>退出时保留队列。撤回上报许可时，等当前请求退出后清理再释放目录所有权。</summary>
    private Task StopTimers(bool discardPending = false, DateOnly? suppressDay = null)
    {
        try
        {
            _heartbeatTimer?.Stop();
            _heartbeatTimer = null;
            _dailyStop.Cancel();
            _http.Dispose();
        }
        catch (Exception error)
        {
            FailureLog.Write("telemetry.stop", code: error.HResult, level: FailureLog.Level.Warning);
        }

        var owner = _owner;
        _owner = null;
        if (!discardPending && _dailyTask is not { IsCompleted: false })
        {
            owner?.Dispose();
            return Task.CompletedTask;
        }

        return (_dailyTask ?? Task.CompletedTask).ContinueWith(_ =>
        {
            using (owner)
            {
                if (discardPending && owner is not null) DiscardPendingUploads(_dir, suppressDay);
            }
        }, TaskScheduler.Default);
    }
}
