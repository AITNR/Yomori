// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>
/// 主控端与目标会话 Agent 之间的通信桥（**每通道一个实例**）。
///
/// 两个 Windows 用户会话之间不能直接通信，因此统一走共享目录下的一组文件：
///   command.json  主控端写、Agent 读（要执行的任务快照）
///   status.json   Agent 写、主控端读（进度 + 事件流）
///   stop.json     主控端写、Agent 读（请求停止 / 紧急停止）
///   stats.json    Agent 写、主控端读（本轮跑完后发布的耗时统计快照）
/// 状态文件写入走"临时文件 + 原子替换"；实时日志使用独立追加式 NDJSON，
/// 读取容忍并发 IOException 并重试，
/// 避免主控端正在读时 Agent 正好重写导致解析到半个文件。
///
/// 为什么改成实例类：多会话通道并行时，每个通道必须有自己的一座桥
/// （同一个 command.json 会被多个代理抢读，任务就串了）。
/// 目录由 <see cref="RdpChannelPaths"/> 按通道/用户名派生，两端各自推算出同一个路径。
/// </summary>
public sealed class RdpBridge : IRdpChannelGateway
{
    private const int MaxEvents = 500;
    private const int ReadRetry = 5;
    private const int MaxLiveLogReadBytes = 512 * 1024;
    // Keep the historical session contract: a normal 220-row burst is consumed in one tick.
    // The 512 KiB byte limit remains the primary backlog/allocation boundary.
    private const int MaxLiveLogLinesPerRead = 500;
    private const int MaxStatusReadBytes = 1024 * 1024;
    private const int CacheScavengeInterval = 64;

    /// <summary>耗时统计快照的文件名（Agent 写、主控端读）。</summary>
    public const string StatsFileName = "stats.json";
    public const string LiveLogFilePrefix = "live-log-";
    public const string LiveLogFileSuffix = ".ndjson";

    private static readonly object CacheGate = new();
    private static readonly Dictionary<string, WeakReference<RdpBridge>> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static int _cacheAccesses;

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly object _liveLogWriteGate = new();
    private readonly object _statusWriteGate = new();
    private readonly object _readFailureGate = new();
    private readonly FailureLog.RepeatedFailure _readCommandFailure = new("rdp-bridge.read-command");
    private readonly FailureLog.RepeatedFailure _readStatusFailure = new("rdp-bridge.read-status");
    private readonly FailureLog.RepeatedFailure _reloadStatusFailure = new("rdp-bridge.reload-status");
    private readonly FailureLog.RepeatedFailure _readStopFailure = new("rdp-bridge.read-stop");
    private readonly FailureLog.RepeatedFailure _readLiveLogFailure = new("rdp-bridge.read-live-log");
    private readonly FailureLog.RepeatedStatus _liveLogReadLimit = new("rdp-bridge.live-log-no-delimiter");
    private static readonly Encoding StrictLiveLogUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly JsonSerializerOptions LiveLogOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>建一座指向指定目录的桥。目录选取请优先用 <see cref="For"/> / <see cref="ForChannel"/>。</summary>
    public RdpBridge(string directory)
    {
        BridgeDir = NormalizeBridgeDirectory(directory);
    }

    /// <summary>本座桥的共享目录。</summary>
    public string BridgeDir { get; }

    /// <summary>是否用了自定义目录（不是按当前账户派生的默认目录）。</summary>
    public bool IsCustomized =>
        !string.Equals(
            BridgeDir,
            NormalizeBridgeDirectory(null),
            StringComparison.OrdinalIgnoreCase);

    /// <summary>最近一次写入失败的原因，用于界面提示与排障。</summary>
    public string LastError { get; private set; } = string.Empty;

    /// <summary>
    /// 本桥所属通道的标识，用于外部日志分目录。
    ///
    /// 取桥目录的最后一段 —— 它要么是按账户名派生的（<c>zdh</c>），
    /// 要么是自定义桥目录的末段，两端算出同一个名字，天然一致。
    /// 取不到就回落 <c>default</c>，保证路径拼接永远有值。
    /// </summary>
    public string ChannelTag
    {
        get
        {
            try
            {
                var name = new DirectoryInfo(BridgeDir).Name;
                return string.IsNullOrWhiteSpace(name) ? "default" : name;
            }
            catch (Exception error)
            {
                FailureLog.Write("rdp-bridge.channel-tag", error, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                return "default";
            }
        }
    }

    public string CommandPath => Path.Combine(BridgeDir, "command.json");

    public string StatusPath => Path.Combine(BridgeDir, "status.json");

    /// <summary>停止请求文件：主控端写、Agent 读。老版本 Agent 不认识它，写了也不会响应（无害）。</summary>
    public string StopPath => Path.Combine(BridgeDir, "stop.json");

    /// <summary>耗时统计快照文件：Agent 写、主控端读。老版本 Agent 不写它，主控端读不到就退回复本目录兜底。</summary>
    public string StatsPath => Path.Combine(BridgeDir, StatsFileName);

    public string LiveLogPath(string commandId) =>
        Path.Combine(BridgeDir, $"{LiveLogFilePrefix}{SafeFilePart(commandId)}{LiveLogFileSuffix}");

    private static string SafeFilePart(string value)
    {
        var text = string.IsNullOrWhiteSpace(value) ? "unknown" : value.Trim();
        var invalid = Path.GetInvalidFileNameChars();
        return new string(text.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray());
    }

    // ---------------- 桥实例的选取 ----------------

    /// <summary>
    /// 默认桥目录：<c>&lt;ProgramData&gt;\Yomori\rdp\&lt;当前账户&gt;</c>。
    /// 代理侧按"自己在哪个账户"算，主控端按"通道配的账户"算，两边自然对齐。
    /// </summary>
    public static string DefaultBridgeDir() => RdpChannelPaths.AgentBridgeDir(Environment.UserName);

    /// <summary>按目录取桥实例（同目录复用同一实例）。传空 = 默认目录。</summary>
    public static RdpBridge For(string? directory)
    {
        var key = NormalizeBridgeDirectory(directory);

        lock (CacheGate)
        {
            if (Cache.TryGetValue(key, out var reference) && reference.TryGetTarget(out var bridge))
            {
                ScavengeDeadCacheEntries();
                return bridge;
            }

            bridge = new RdpBridge(key);
            Cache[key] = new WeakReference<RdpBridge>(bridge);
            ScavengeDeadCacheEntries();
            return bridge;
        }
    }

    private static string NormalizeBridgeDirectory(string? directory)
    {
        var text = (directory ?? string.Empty).Trim();
        var expanded = text.Length == 0 ? DefaultBridgeDir() : Environment.ExpandEnvironmentVariables(text);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(expanded));
    }

    private static void ScavengeDeadCacheEntries()
    {
        if ((++_cacheAccesses & (CacheScavengeInterval - 1)) != 0)
        {
            return;
        }

        foreach (var key in Cache.Where(pair => !pair.Value.TryGetTarget(out _)).Select(pair => pair.Key).ToArray())
        {
            Cache.Remove(key);
        }
    }

    /// <summary>按通道取桥实例：配了 bridge_path 用它，否则按通道账户派生。</summary>
    public static RdpBridge ForChannel(RdpChannel? channel) =>
        For(RdpChannelPaths.BridgeDirFor(channel));

    /// <summary>
    /// Agent 进程用的桥。
    /// 启动时由 <see cref="ConfigureAgent"/> 设定（命令行 --bridge: 优先，否则按当前账户派生）。
    /// </summary>
    public static RdpBridge Agent { get; private set; } = For(null);

    /// <summary>Agent 启动时确定自己该读写哪座桥。</summary>
    public static void ConfigureAgent(string? customPath)
    {
        Agent = For(customPath);
    }

    // ---------------- 共享目录 ----------------

    public void EnsureDirectory()
    {
        try
        {
            Directory.CreateDirectory(BridgeDir);
        }
        catch (Exception error)
        {
            FailureLog.Write("rdp-bridge.ensure-directory", error);
        }
    }

    /// <summary>在资源管理器里打开共享目录（排障用）。</summary>
    public void OpenBridgeFolder()
    {
        EnsureDirectory();
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe")
            {
                Arguments = $"\"{BridgeDir}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception error)
        {
            FailureLog.Write("rdp-bridge.open-directory", error);
        }
    }

    // ---------------- 主控端：下发指令 ----------------

    public bool WriteCommand(RdpCommand command)
    {
        if (command.Tasks.Any(task => task.Enabled && task.MasPlugin != null))
        {
            LastError = "MAS 任务需要本机实时代理连接，文件桥无法处理执行器回执。请更新代理并重新连接。";
            FailureLog.Write("mas.file-bridge.unsupported", correlation: command.Id);
            return false;
        }
        try
        {
            EnsureDirectory();
            LastError = string.Empty;
            var dispatch = new RdpCommand
            {
                Id = command.Id,
                CreatedAt = command.CreatedAt,
                ControllerUser = command.ControllerUser,
                Tasks = command.Tasks.Select(task =>
                {
                    // File-bridge commands are written to a shared directory. Disabled MAS
                    // tasks and ordinary tasks may still reference an encrypted profile; strip
                    // it from the dispatch copy only, leaving the caller's object untouched.
                    var copy = task.Clone();
                    copy.MasProfileJson = null;
                    return copy;
                }).ToList(),
                ShutdownAfterDone = command.ShutdownAfterDone,
                ShutdownDelaySeconds = command.ShutdownDelaySeconds,
                EnableTimeoutScreenshot = command.EnableTimeoutScreenshot,
                EnableLogErrorScreenshot = command.EnableLogErrorScreenshot,
                EnableModelLogErrorScreenshot = command.EnableModelLogErrorScreenshot,
                PreWaitDoneForOrder = command.PreWaitDoneForOrder,
                NotifyOnTaskDone = command.NotifyOnTaskDone,
                NotifyOnAllDone = command.NotifyOnAllDone,
            };
            if (!WriteAtomic(CommandPath, JsonSerializer.Serialize(dispatch, WriteOptions), command.Id))
            {
                return false;
            }

            // 下发新指令即清场：上一轮没被消费的 stop.json 不该带进新一轮。
            // （不靠 CommandId 兜底就够了的说法是错的 —— 排障时那份残留文件会让人
            //  误判"停止请求压根没写进去"，而且老版本代理的归属校验更弱。）
            TryDeleteQuietly(StopPath, "rdp-bridge.clear-stop", command.Id);
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            FailureLog.Write("rdp-bridge.write-command", ex, command?.Id);
            return false;
        }
    }

    /// <summary>清空上一次的状态，并写入一个 idle 占位，让主控端立刻知道 Agent 还没接手。</summary>
    public void ResetStatus(string commandId)
    {
        var status = new RdpStatus
        {
            CommandId = commandId,
            Phase = "idle",
            StatusText = "等待目标会话中的Yomori接管…",
        };
        try
        {
            EnsureDirectory();
            LastError = string.Empty;
            WriteAtomic(StatusPath, JsonSerializer.Serialize(status, WriteOptions), commandId);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            FailureLog.Write("rdp-bridge.reset-status", ex, commandId);
        }
    }

    // ---------------- 主控端：请求停止 ----------------

    /// <summary>请求目标会话停止当前指令（Agent 每秒检查一次）。</summary>
    public bool WriteStop(string commandId, bool emergency)
    {
        try
        {
            EnsureDirectory();
            LastError = string.Empty;
            var request = new RdpStopRequest { CommandId = commandId ?? string.Empty, Emergency = emergency };
            return WriteAtomic(StopPath, JsonSerializer.Serialize(request, WriteOptions), commandId);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            FailureLog.Write("rdp-bridge.write-stop", ex, commandId);
            return false;
        }
    }

    /// <summary>读停止请求（Agent 侧）。读不到或解析失败都返回 null。</summary>
    public RdpStopRequest? TryReadStop() => ReadPollingFile<RdpStopRequest>(StopPath, _readStopFailure);

    /// <summary>
    /// Agent 侧判定：是否有人请求停止**当前这条指令**。
    /// 归属校验不可省 —— 桥里可能残留上一轮指令的 stop.json，
    /// 不校验的话新指令一启动就会被它立刻停掉。
    /// </summary>
    public bool IsStopRequested(string currentCommandId, out bool emergency)
    {
        emergency = false;
        var request = ReadPollingFile<RdpStopRequest>(StopPath, _readStopFailure, correlation: currentCommandId);
        if (request is null || string.IsNullOrEmpty(currentCommandId))
        {
            return false;
        }

        if (!string.Equals(request.CommandId, currentCommandId, StringComparison.Ordinal))
        {
            return false;
        }

        emergency = request.Emergency;
        return true;
    }

    /// <summary>处理完停止请求后删掉它，避免重复触发。</summary>
    public void ClearStop()
    {
        TryDeleteQuietly(StopPath, "rdp-bridge.clear-stop");
    }

    // ---------------- Agent：回写状态 ----------------

    /// <summary>Agent 的进度、完成与诊断回调可能并行；串行化状态读改写。</summary>
    public bool UpdateStatus(Func<RdpStatus, RdpStatus> mutator)
    {
        lock (_statusWriteGate) return UpdateStatusCore(mutator);
    }

    private bool UpdateStatusCore(Func<RdpStatus, RdpStatus> mutator)
    {
        string? commandId = null;
        try
        {
            EnsureDirectory();
            LastError = string.Empty;
            var status = ReadPollingFile<RdpStatus>(StatusPath, _reloadStatusFailure, MaxStatusReadBytes) ?? new RdpStatus();

            commandId = status.CommandId;
            status = mutator(status);
            commandId = status.CommandId;

            status.UpdatedAt = DateTimeOffset.Now.ToString("o");
            status.Events = TrimEvents(status.Events);

            return WriteAtomic(StatusPath, JsonSerializer.Serialize(status, WriteOptions), status.CommandId);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            FailureLog.Write("rdp-bridge.update-status", ex, commandId);
            return false;
        }
    }

    /// <summary>Agent 追加一条事件，序号自增。</summary>
    public static void AppendEvent(RdpStatus current, RdpTaskEvent ev)
    {
        current.Events.Add(ev);
    }

    /// <summary>把事件列表裁剪到上限，只保留最新的若干条（纯逻辑，不碰文件）。</summary>
    public static List<RdpTaskEvent> TrimEvents(List<RdpTaskEvent>? events)
    {
        if (events is null)
        {
            return new List<RdpTaskEvent>();
        }

        return events.Count <= MaxEvents
            ? events
            : events.GetRange(events.Count - MaxEvents, MaxEvents);
    }

    // ---------------- Agent / 主控：独立实时日志 ----------------

    /// <summary>Agent 批量追加实时日志；不会读改写 status.json。</summary>
    public bool AppendLiveLogBatch(string commandId, IReadOnlyList<RdpLiveLog> logs)
    {
        if (logs.Count == 0 || string.IsNullOrWhiteSpace(commandId)) return true;
        lock (_liveLogWriteGate)
        {
            EnsureDirectory();
            try
            {
                var path = LiveLogPath(commandId);
                GrantUsersFullControl(path, commandId);
                // Each record must be a single physical line, including messages with newlines.
                var buffer = new StringBuilder();
                foreach (var log in logs)
                {
                    if (log is null || string.IsNullOrWhiteSpace(log.Message)) continue;
                    log.CommandId = commandId;
                    buffer.Append(JsonSerializer.Serialize(log, LiveLogOptions)).Append('\n');
                }

                var bytes = Encoding.UTF8.GetBytes(buffer.ToString());
                using (var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite))
                {
                    var start = stream.Length;
                    stream.Position = start;
                    try
                    {
                        stream.Write(bytes);
                        stream.Flush();
                    }
                    catch
                    {
                        if (FailureLog.HandledRouteTraceEnabled)
                            FailureLog.Write("catch-route.forwarded.rdp-bridge.append-live-log-bat.40c8a19d", handledRoute: true);
                        // A retry must not leave a partial JSON row ahead of the next batch.
                        try { stream.SetLength(start); }
                        catch (Exception error) { FailureLog.Write("rdp-bridge.rollback-append", error, commandId); }
                        throw;
                    }
                }
                GrantUsersFullControl(path, commandId);
                LastError = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                FailureLog.Write("rdp-bridge.append-live-log", ex, commandId);
                return false;
            }
        }
    }

    /// <summary>Only delete this feature's old per-command transport files; keep the current run.</summary>
    public void PruneLiveLogs(string currentCommandId, int keepFiles = 30)
    {
        try
        {
            var current = LiveLogPath(currentCommandId);
            foreach (var file in Directory.EnumerateFiles(BridgeDir, "live-log-*.ndjson")
                .Where(f => !string.Equals(f, current, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(File.GetLastWriteTimeUtc).Skip(Math.Max(1, keepFiles) - 1))
            {
                TryDeleteQuietly(file, "rdp-bridge.delete-old-live-log", currentCommandId);
            }
        }
        catch (DirectoryNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.rdp-bridge.prune-live-logs.60d7b875", handledRoute: true);
        }
        catch (Exception error)
        {
            FailureLog.Write("rdp-bridge.prune-live-logs", error, currentCommandId, level: FailureLog.Level.Warning);
        }
    }

    /// <summary>主控从字节偏移读取完整 NDJSON 行；半行保留到下一次读取。</summary>
    public bool TryReadLiveLogs(string commandId, ref long byteOffset, out List<RdpLiveLog> logs)
    {
        logs = new List<RdpLiveLog>();
        if (string.IsNullOrWhiteSpace(commandId))
        {
            return false;
        }

        try
        {
            using var stream = new FileStream(LiveLogPath(commandId), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var lengthAtOpen = stream.Length;
            if (byteOffset < 0 || byteOffset > lengthAtOpen)
            {
                FailureLog.Write("rdp-bridge.live-log-offset-reset", correlation: commandId,
                    code: byteOffset < 0 ? 1 : 2, level: FailureLog.Level.Warning);
                byteOffset = 0;
            }

            stream.Position = byteOffset;
            // Bound each poll so a backlog cannot allocate an entire run on the UI thread.
            var count = (int)Math.Min(MaxLiveLogReadBytes, lengthAtOpen - byteOffset);
            var bytes = new byte[count];
            var read = 0;
            while (read < bytes.Length)
            {
                var n = stream.Read(bytes, read, bytes.Length - read);
                if (n == 0)
                {
                    break;
                }

                read += n;
            }

            var completeEnd = 0;
            var invalidRows = 0;
            var invalidEncodingRows = 0;
            var emptyRows = 0;
            var otherCommandRows = 0;
            JsonException? firstInvalidRow = null;
            DecoderFallbackException? firstEncodingError = null;
            for (var i = 0; i < read; i++)
            {
                if (bytes[i] != (byte)'\n')
                {
                    continue;
                }

                var length = i - completeEnd;
                if (length > 0 && bytes[completeEnd + length - 1] == (byte)'\r')
                {
                    length--;
                }

                if (length > 0)
                {
                    try
                    {
                        var line = StrictLiveLogUtf8.GetString(bytes, completeEnd, length);
                        var item = JsonSerializer.Deserialize<RdpLiveLog>(line, ReadOptions);
                        if (item is null || string.IsNullOrEmpty(item.CommandId) || string.IsNullOrEmpty(item.Message)) emptyRows++;
                        else if (!string.Equals(item.CommandId, commandId, StringComparison.Ordinal)) otherCommandRows++;
                        else
                        {
                            logs.Add(item);
                            if (logs.Count >= MaxLiveLogLinesPerRead)
                            {
                                completeEnd = i + 1;
                                break;
                            }
                        }
                    }
                    catch (DecoderFallbackException error)
                    {
                        if (FailureLog.HandledRouteTraceEnabled)
                            FailureLog.Write("catch-route.delegated.rdp-bridge.try-read-live-logs.0bd2cb3d", handledRoute: true);
                        firstEncodingError ??= error;
                        invalidEncodingRows++;
                    }
                    catch (JsonException error)
                    {
                        if (FailureLog.HandledRouteTraceEnabled)
                            FailureLog.Write("catch-route.delegated.rdp-bridge.try-read-live-logs.b62229dc", handledRoute: true);
                        // Consume malformed rows so one bad line cannot block later logs.
                        firstInvalidRow ??= error;
                        invalidRows++;
                    }
                }

                completeEnd = i + 1;
            }

            byteOffset += completeEnd;
            if (firstInvalidRow is not null)
            {
                FailureLog.Write("rdp-bridge.invalid-live-log-rows", firstInvalidRow, commandId,
                    level: FailureLog.Level.Warning, observations: invalidRows);
            }
            if (firstEncodingError is not null)
                FailureLog.Write("rdp-bridge.invalid-live-log-encoding", firstEncodingError, commandId,
                    level: FailureLog.Level.Warning, observations: invalidEncodingRows);
            if (emptyRows > 0)
                FailureLog.Write("rdp-bridge.empty-live-log-records", correlation: commandId,
                    level: FailureLog.Level.Warning, observations: emptyRows);
            if (otherCommandRows > 0)
                FailureLog.Write("rdp-bridge.live-log-command-mismatch", correlation: commandId,
                    level: FailureLog.Level.Warning, observations: otherCommandRows);
            _liveLogReadLimit.Observe(completeEnd == 0 && read == MaxLiveLogReadBytes ? read : 0, commandId);
            lock (_readFailureGate) _readLiveLogFailure.End(recovered: true);
            return true;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.rdp-bridge.try-read-live-logs.005a1e0b", handledRoute: true);
            _liveLogReadLimit.End();
            lock (_readFailureGate) _readLiveLogFailure.End(recovered: false);
            return false;
        }
        catch (Exception error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.rdp-bridge.try-read-live-logs.5ebdeeb9", handledRoute: true);
            lock (_readFailureGate) _readLiveLogFailure.Report(error, commandId);
            return false;
        }
    }

    // ---------------- Agent：发布耗时统计快照 ----------------

    /// <summary>
    /// Agent 侧：把本账户累积的耗时统计（已合并的历史平均值）发布到桥目录。
    ///
    /// 为什么非要走这一步：耗时统计写在**代理自己那份副本**的 runtime_stats\&lt;账户&gt; 下
    /// （见 AppPaths.AgentMode）。主控端既不知道副本落在了 agent 还是 agent_b 槽，
    /// 目标是远程主机时更是根本读不到对方的 ProgramData —— 于是"耗时统计"页永远空白。
    /// 桥是两端唯一约定的共享位置，发布到这里主控端才有得可读。
    ///
    /// 发布的是**合并后的全量历史**而不是本次会话：这样重发同一份内容的多次写入是幂等的，
    /// 主控端也不必自己去重。
    /// </summary>
    public bool WriteStatsSnapshot(Dictionary<string, RuntimeHistoryItem> history, string? commandId = null)
    {
        try
        {
            EnsureDirectory();
            LastError = string.Empty;
            return WriteAtomic(StatsPath, JsonSerializer.Serialize(history, WriteOptions), commandId);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            FailureLog.Write("rdp-bridge.write-stats", ex, commandId);
            return false;
        }
    }

    /// <summary>主控端侧：读本桥的统计快照。文件不存在 / 空内容 / 解析失败一律返回 null。</summary>
    public Dictionary<string, RuntimeHistoryItem>? TryReadStatsSnapshot() => TryReadStatsSnapshot(null);

    internal Dictionary<string, RuntimeHistoryItem>? TryReadStatsSnapshot(string? correlation)
    {
        var retries = 0;
        var stage = "rdp-bridge.read-stats";
        try
        {
            var text = ReadTextWithRetry(StatsPath, missingIsNormal: true, onRetry: (attempt, error) =>
            {
                correlation ??= Guid.NewGuid().ToString("N")[..12];
                retries = attempt;
                FailureLog.Write("rdp-bridge.read-stats-retry", error, correlation,
                    level: FailureLog.Level.Warning, observations: attempt);
            });
            if (retries > 0)
                FailureLog.Write("rdp-bridge.read-stats-recovered", correlation: correlation,
                    level: FailureLog.Level.Info, observations: retries + 1);
            if (string.IsNullOrWhiteSpace(text))
            {
                FailureLog.Write("rdp-bridge.stats-file-empty", correlation: correlation, level: FailureLog.Level.Warning);
                return null;
            }

            stage = "rdp-bridge.parse-stats";
            var history = JsonSerializer.Deserialize<Dictionary<string, RuntimeHistoryItem>>(text, ReadOptions);
            if (history is null)
            {
                FailureLog.Write("rdp-bridge.stats-content-invalid", correlation: correlation, level: FailureLog.Level.Warning);
                return null;
            }
            var invalid = history.Where(pair => pair.Value is null).Select(pair => pair.Key).ToArray();
            if (invalid.Length > 0)
            {
                FailureLog.Write("rdp-bridge.invalid-stats-rows", correlation: correlation,
                    level: FailureLog.Level.Warning, observations: invalid.Length);
                foreach (var key in invalid) history.Remove(key);
            }
            return history.Count > 0 ? history : null;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            if (retries > 0)
                FailureLog.Write("rdp-bridge.stats-missing-after-retry", error, correlation,
                    level: FailureLog.Level.Info, observations: retries + 1);
            return null;
        }
        catch (Exception error)
        {
            FailureLog.Write(stage, error, correlation,
                observations: stage == "rdp-bridge.read-stats" ? retries + 1 : null);
            return null;
        }
    }

    public static RdpTaskEvent MakeEvent(RdpStatus current, string kind, string message, string taskName = "",
        int index = 0, int total = 0, int elapsedSeconds = 0, bool abnormal = false)
    {
        var nextSeq = current.Events.Count == 0 ? 1 : current.Events[^1].Seq + 1;
        return new RdpTaskEvent
        {
            Seq = nextSeq,
            Kind = kind,
            Time = DateTime.Now.ToString("HH:mm:ss"),
            TaskName = taskName,
            Message = message,
            Index = index,
            Total = total,
            ElapsedSeconds = elapsedSeconds,
            IsAbnormal = abnormal,
        };
    }

    // ---------------- 双方通用读取 ----------------

    public bool TryReadCommand(out RdpCommand? command)
    {
        command = ReadPollingFile<RdpCommand>(CommandPath, _readCommandFailure);
        return command is not null;
    }

    public RdpStatus? TryReadStatus() => TryReadStatus(null);

    public RdpStatus? TryReadStatus(string? correlation) =>
        ReadPollingFile<RdpStatus>(StatusPath, _readStatusFailure, MaxStatusReadBytes, correlation);

    private T? ReadPollingFile<T>(string path, FailureLog.RepeatedFailure failure, int? maxBytes = null,
        string? correlation = null) where T : class
    {
        try
        {
            var text = ReadTextWithRetry(path, maxBytes, missingIsNormal: true, onRetry: (_, error) =>
            {
                lock (_readFailureGate) failure.Report(error, correlation);
            });
            var record = string.IsNullOrWhiteSpace(text)
                ? null
                : JsonSerializer.Deserialize<T>(text, ReadOptions) ?? throw new InvalidDataException();
            lock (_readFailureGate) failure.End(recovered: true);
            return record;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.rdp-bridge.read-polling-file.e30979a6", handledRoute: true);
            lock (_readFailureGate) failure.End(recovered: false);
            return null;
        }
        catch (Exception error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.rdp-bridge.read-polling-file.57256566", handledRoute: true);
            lock (_readFailureGate) failure.Report(error, correlation);
            return null;
        }
    }

    /// <summary>
    /// 清掉指令文件（Agent 读到并接管后调用，防止代理被再次拉起时重复执行同一批任务）。
    ///
    /// 首选直接删。跨账户场景下删除可能被 ACL 拦（指令文件是主控端账户创建的），
    /// 这时退化为清空内容 —— 效果一样：读取方看到空内容会当作"没有指令"。
    /// </summary>
    public void ConsumeCommand()
    {
        var path = CommandPath;

        try
        {
            File.Delete(path);
            return;
        }
        catch (DirectoryNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.rdp-bridge.consume-command.5fc105ef", handledRoute: true);
            return;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException)
        {
            FailureLog.Write("rdp-bridge.delete-command", error, level: FailureLog.Level.Warning);
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Truncate, FileAccess.Write, FileShare.Read);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.rdp-bridge.consume-command.5ef96c4a", handledRoute: true);
        }
        catch (Exception error)
        {
            FailureLog.Write("rdp-bridge.clear-command-content", error);
        }
    }

    // ---------------- 内部实现 ----------------

    /// <summary>
    /// 写文件。按可靠性从高到低尝试三种方式：
    ///   1. 临时文件 + 原子替换（读取方永远看不到半截内容）
    ///   2. 删掉目标再重命名（目标文件不允许被覆盖时）
    ///   3. 直接覆写（前面都不行时的兜底）
    /// 跨账户场景下目标文件是另一个账户创建的，ACL 常常不允许删除，
    /// 所以必须有兜底 —— 写不进去会让整个任务链路断掉，比"可能读到半截"严重得多。
    /// </summary>
    private bool WriteAtomic(string path, string content, string? correlation = null)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // 先放开目标文件的权限。必须放在替换之前：
        // 否则别的账户创建的文件会一直挡住后续所有写入。
        GrantUsersFullControl(path, correlation);

        var temp = path + ".tmp";
        try
        {
            File.WriteAllText(temp, content, new UTF8Encoding(false));
            GrantUsersFullControl(temp, correlation);
        }
        catch (Exception error)
        {
            FailureLog.Write("rdp-bridge.write-temp", error, correlation, level: FailureLog.Level.Warning);
            TryDeleteQuietly(temp, "rdp-bridge.delete-temp", correlation);
            return OverwriteDirectly(path, content, correlation);
        }

        // 方式 1：原子替换
        try
        {
            File.Move(temp, path, overwrite: true);
            GrantUsersFullControl(path, correlation);
            return true;
        }
        catch (Exception error)
        {
            FailureLog.Write("rdp-bridge.replace-file", error, correlation, level: FailureLog.Level.Warning);
        }

        // 方式 2：先删目标再重命名
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            File.Move(temp, path);
            GrantUsersFullControl(path, correlation);
            return true;
        }
        catch (Exception error)
        {
            FailureLog.Write("rdp-bridge.rename-file", error, correlation, level: FailureLog.Level.Warning);
        }

        // 方式 3：直接覆写
        TryDeleteQuietly(temp, "rdp-bridge.delete-temp", correlation);
        return OverwriteDirectly(path, content, correlation);
    }

    /// <summary>兜底写入：直接覆写目标文件。失败时抛异常，由调用方记录 LastError。</summary>
    private bool OverwriteDirectly(string path, string content, string? correlation)
    {
        try
        {
            File.WriteAllText(path, content, new UTF8Encoding(false));
            GrantUsersFullControl(path, correlation);
            return true;
        }
        catch (Exception ex)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.rdp-bridge.overwrite-directly.ad9c5638", handledRoute: true);
            LastError = ex.Message;
            throw;
        }
    }

    /// <summary>删文件，失败就算了 —— 只是清理临时文件，不该影响主流程。</summary>
    private static void TryDeleteQuietly(string path, string operation, string? correlation = null)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.rdp-bridge.try-delete-quietly.5c6093b8", handledRoute: true);
        }
        catch (Exception error)
        {
            FailureLog.Write(operation, error, correlation, level: FailureLog.Level.Warning);
        }
    }

    /// <summary>
    /// 给文件授予 BUILTIN\Users 完全控制。
    /// 桥目录是跨账户通信用的，两个账户都要能读写对方的文件，默认 ACL 不够。
    /// 授权失败不抛异常 —— 同账户场景本来就不需要，不该因此阻断写入。
    /// </summary>
    private static void GrantUsersFullControl(string path, string? correlation)
    {
        try
        {
            File.GetAttributes(path);
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: false, preserveInheritance: true);
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                FileSystemRights.FullControl,
                AccessControlType.Allow));

            new FileInfo(path).SetAccessControl(security);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.rdp-bridge.grant-users-full-co.6efcc495", handledRoute: true);
        }
        catch (Exception error)
        {
            FailureLog.Write("rdp-bridge.grant-file-access", error, correlation, level: FailureLog.Level.Warning);
        }
    }

    private static string ReadTextWithRetry(string path, int? maxBytes = null, bool missingIsNormal = false,
        Action<int, IOException>? onRetry = null)
    {
        for (var attempt = 0; attempt < ReadRetry; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (maxBytes is int limit)
                {
                    var length = stream.Length;
                    if (length > limit)
                    {
                        throw new InvalidDataException($"文件超过读取上限（{limit} 字节）");
                    }

                    var bytes = new byte[(int)length];
                    var read = 0;
                    while (read < bytes.Length)
                    {
                        var count = stream.Read(bytes, read, bytes.Length - read);
                        if (count == 0) { break; }
                        read += count;
                    }

                    return DecodeBoundedText(bytes, read);
                }

                using var reader = new StreamReader(stream, Encoding.UTF8);
                return reader.ReadToEnd();
            }
            catch (IOException error) when (attempt < ReadRetry - 1 &&
                !(missingIsNormal && error is (FileNotFoundException or DirectoryNotFoundException)))
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.rdp-bridge.read-text-with-retr.66d02e8b", handledRoute: true);
                onRetry?.Invoke(attempt + 1, error);
                System.Threading.Thread.Sleep(40);
            }
        }

        return string.Empty;
    }

    private static string DecodeBoundedText(byte[] bytes, int count)
    {
        using var memory = new MemoryStream(bytes, 0, count, writable: false);
        using var reader = new StreamReader(memory, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
}
