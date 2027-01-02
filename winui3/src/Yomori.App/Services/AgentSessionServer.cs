// -*- coding: utf-8 -*-
// 主控侧 TCP 会话服务端（P0.5c）。
//
// 一个实例对应一个账户（一个端口）：这样在 challenge 阶段就能确定该用哪份 agent.key，
// 不需要等 hello 上报账户名再回头查密钥。
//
// 安全纪律：
//   1. 只绑 127.0.0.1；
//   2. 认证失败只回 hello_reject，不做任何命令下发；
//   3. 同一账户只保留一条会话，新连接顶掉旧连接（旧连接收到 bye）；
//   4. 写端单线程独占，见 AgentFrameWriter。

using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class AgentSessionServer : IDisposable
{
    private const int HandshakeTimeoutMs = 5000;

    private readonly int _port;
    private readonly string _slug;
    private readonly string _keyPath;
    private readonly string? _channelId;
    private readonly string? _rawArchiveRoot;
    private readonly string? _rawArchiveTag;
    private readonly Action<string> _log;
    private readonly Channel<StatusFrame> _statuses = Channel.CreateUnbounded<StatusFrame>();
    private readonly Channel<LogFrame> _logs = Channel.CreateUnbounded<LogFrame>();
    private readonly Channel<StatsFrame> _stats = Channel.CreateUnbounded<StatsFrame>();
    private readonly Channel<ShotFrame> _shots = Channel.CreateUnbounded<ShotFrame>();
    private readonly object _gate = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private volatile AgentSession? _session;
    private int _boundPort;
    private int _authFailures;
    private long? _cooldownStarted;
    private bool _disposed;

    public AgentSessionServer(int port, string slug, string keyPath, Action<string> log, string? channelId = null,
        string? rawArchiveRoot = null, string? rawArchiveTag = null)
    {
        _port = port;
        _boundPort = port;
        _slug = slug;
        _keyPath = keyPath;
        _channelId = channelId;
        _rawArchiveRoot = rawArchiveRoot;
        _rawArchiveTag = rawArchiveTag;
        _log = log;
    }

    public ChannelReader<StatusFrame> Statuses => _statuses.Reader;
    public ChannelReader<LogFrame> Logs => _logs.Reader;
    public ChannelReader<StatsFrame> Stats => _stats.Reader;
    internal int ListeningPort => (_listener?.LocalEndpoint as IPEndPoint)?.Port ?? 0;
    public ChannelReader<ShotFrame> Shots => _shots.Reader;

    /// <summary>会话是否建立且 20 秒内有消息。</summary>
    public bool IsOnline
    {
        get
        {
            var session = _session;
            return session is not null && session.IsFresh;
        }
    }

    public string? AgentVersion => _session?.Version;
    public string? Integrity => _session?.Integrity;
    public string? Implementation => _session?.Implementation;
    public StatusFrame? LastStatus => _session?.LastStatus;
    public AckFrame? LastAck => _session?.LastAck;
    internal int BoundPort => Volatile.Read(ref _boundPort);
    internal string? ChannelId => _channelId;

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_listener is not null) return;

            var listener = new TcpListener(IPAddress.Loopback, _port);
            try { listener.Start(); }
            catch (SocketException ex)
            {
                FailureLog.Write("agent-server.listen", ex, _channelId, _port);
                throw new InvalidOperationException(
                    $"代理监听端口 {_port}（账户 {_slug}）无法绑定：{ex.SocketErrorCode}。请在通道设置里改端口。", ex);
            }

            Volatile.Write(ref _boundPort, ((IPEndPoint)listener.LocalEndpoint).Port);
            _listener = listener;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _acceptTask = Task.Run(() => AcceptLoopAsync(listener, token));
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient? tcp = null;
            try
            {
                tcp = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(tcp, token));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.agent-session-server.accept-loop-async.ee0ff834", handledRoute: true);
                break;
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested) break;
                FailureLog.Write("agent-server.accept", ex, _channelId, BoundPort);
                Log($"接受代理连接失败：{ex.GetType().Name}（0x{ex.HResult:X8}）。");
                try { tcp?.Dispose(); }
                catch (Exception error) { FailureLog.Write("agent-server.close-accepted-socket", error, _channelId, BoundPort); }
                await Task.Delay(250).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleClientAsync(TcpClient tcp, CancellationToken token)
    {
        var correlation = Guid.NewGuid().ToString("N")[..12];
        var stage = "agent-server.read-key";
        AgentSession? activeSession = null;
        try
        {
            // Bound synchronous legacy writes too, including a best-effort bye when replacing a connection.
            tcp.SendTimeout = 3000;
            token.ThrowIfCancellationRequested();
            var key = AgentKeyStore.ReadKey(_keyPath, correlation);
            if (key is null)
            {
                FailureLog.Write("agent-server.key-unavailable", correlation: correlation, code: BoundPort);
                Log($"拒绝代理连接：未配置 {_slug} 的 agent.key。诊断编号 {correlation}。", correlation);
                return;
            }

            if (IsCoolingDown())
            {
                FailureLog.Write("agent-server.auth-cooldown-rejected", correlation: correlation, code: BoundPort, level: FailureLog.Level.Warning);
                Log($"代理认证冷却中，拒绝 {_slug} 的连接。", correlation);
                return;
            }

            using var timeout = new CancellationTokenSource(HandshakeTimeoutMs);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);

            stage = "agent-server.open-stream";
            tcp.SendTimeout = HandshakeTimeoutMs;
            var stream = tcp.GetStream();
            var reader = new AgentFrameReader(stream);
            var writer = new AgentFrameWriter(stream);

            stage = "agent-server.send-challenge";
            var nonce = RandomNumberGenerator.GetBytes(32);
            writer.Write(new ChallengeFrame { Nonce = Convert.ToBase64String(nonce) });

            stage = "agent-server.read-auth";
            var auth = await reader.ReadFrameAsync(linked.Token).ConfigureAwait(false);
            if (auth is not AuthFrame authFrame)
            {
                FailureLog.Write("agent-server.handshake-missing-auth", correlation: correlation, code: BoundPort);
                stage = "agent-server.send-rejection";
                await RejectAsync(writer, "握手首帧不是 auth").ConfigureAwait(false);
                return;
            }

            stage = "agent-server.decode-auth";
            var expected = AgentKeyStore.ComputeMac(
                key, nonce, Convert.FromBase64String(authFrame.AgentNonce));
            var actual = Convert.FromBase64String(authFrame.Mac);
            if (!AgentKeyStore.FixedTimeEquals(expected, actual))
            {
                // 单次失败也要留痕：连续三次才写冷却日志会让运维在排查「代理连不上」时
                // 完全看不到真正的拒绝原因。只写原因，不写 nonce / MAC / 密码。
                Log($"拒绝代理连接：{_slug} 认证失败。诊断编号 {correlation}。", correlation);
                FailureLog.Write("agent-server.authentication-rejected", correlation: correlation, code: BoundPort);
                RegisterAuthFailure(correlation);
                // 代理按协议在 auth 后紧接着发 hello。若不先把在途的 hello 读干净，
                // 带未读入站数据关闭 socket 会发 RST，客户端还没读到 hello_reject
                // 就先收到 connection reset，拒绝原因彻底丢失。
                await DrainPendingFrameAsync(reader, linked.Token, correlation).ConfigureAwait(false);
                stage = "agent-server.send-rejection";
                await RejectAsync(writer, "认证失败").ConfigureAwait(false);
                return;
            }

            stage = "agent-server.read-hello";
            var hello = await reader.ReadFrameAsync(linked.Token).ConfigureAwait(false);
            if (hello is not HelloFrame helloFrame)
            {
                FailureLog.Write("agent-server.handshake-missing-hello", correlation: correlation, code: BoundPort);
                stage = "agent-server.send-rejection";
                await RejectAsync(writer, "握手第二帧不是 hello").ConfigureAwait(false);
                return;
            }

            if (!string.Equals(helloFrame.User, _slug, StringComparison.OrdinalIgnoreCase))
            {
                FailureLog.Write("agent-server.account-mismatch", correlation: correlation, code: BoundPort);
                Log($"拒绝代理连接：上报账户与 {_slug} 不匹配。诊断编号 {correlation}。", correlation);
                RegisterAuthFailure(correlation);
                stage = "agent-server.send-rejection";
                await RejectAsync(writer, "代理账户与通道不匹配").ConfigureAwait(false);
                return;
            }

            stage = "agent-server.send-hello-ok";
            linked.Token.ThrowIfCancellationRequested();
            var session = new AgentSession(tcp, reader, writer, helloFrame, correlation);
            writer.Write(new HelloOkFrame
            {
                ServerVersion = "3.0.0",
                HeartbeatSeconds = 10,
            });
            activeSession = session;
            AgentSession? old;
            lock (_gate)
            {
                if (_disposed) return;
                token.ThrowIfCancellationRequested();
                _authFailures = 0;
                old = _session;
                old?.Retire();
                _session = session;
            }
            if (old is not null)
            {
                FailureLog.Write("agent-server.connection-replaced", correlation: old.Id, code: old.Pid,
                    level: FailureLog.Level.Info, observations: BoundPort);
                CompleteRequests(old);
                _ = Task.Run(() => old.Close("被新连接替换"));
            }

            FailureLog.Write("agent-server.connection-authenticated", correlation: correlation, code: session.Pid,
                level: FailureLog.Level.Info, observations: BoundPort);
            Log($"代理已连接：{_slug} · {helloFrame.AgentVersion} · {helloFrame.Impl} · {helloFrame.Integrity}。诊断编号 {correlation}。", correlation);

            stage = "agent-server.read-session";
            await ReadLoopAsync(session, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.agent-session-server.handle-client-async.f5624160", handledRoute: true);
        }
        catch (OperationCanceledException ex) when (activeSession is null)
        {
            FailureLog.Write(stage + "-timeout", ex, correlation, BoundPort);
        }
        catch (AgentFrameReadException ex)
        {
            FailureLog.Write(stage + "-" + ex.Reason, ex, correlation, BoundPort, observations: ex.ByteCount);
        }
        catch (JsonException ex)
        {
            FailureLog.Write(stage + "-frame-invalid-json", ex, correlation, BoundPort);
        }
        catch (Exception error) when (activeSession?.IsRetired == true && error is (IOException or ObjectDisposedException or SocketException))
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.agent-session-server.handle-client-async.fe3a0272", handledRoute: true);
            // A replacement deliberately closes this reader. The retirement and any close failure are logged separately.
        }
        catch (Exception ex)
        {
            FailureLog.Write(stage, ex, correlation, BoundPort);
            Log($"代理会话异常：{ex.GetType().Name}（0x{ex.HResult:X8}，端口 {BoundPort}）。诊断编号 {correlation}。", correlation);
        }
        finally
        {
            bool closeHere;
            lock (_gate)
            {
                // Replacement and shutdown own the close once they retire a session.
                closeHere = activeSession?.IsRetired != true;
                activeSession?.Retire();
                if (ReferenceEquals(_session, activeSession)) _session = null;
            }
            if (closeHere)
            {
                try { tcp.Dispose(); }
                catch (Exception error) { FailureLog.Write("agent-server.close-client", error, correlation, BoundPort); }
            }
            if (activeSession is not null) CompleteRequests(activeSession);
        }
    }

    private async Task ReadLoopAsync(AgentSession session, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var frame = await session.Reader.ReadFrameAsync(token).ConfigureAwait(false);
            if (frame is null)
            {
                if (!token.IsCancellationRequested && !session.IsRetired)
                    FailureLog.Write("agent-server.peer-closed", correlation: session.Id, code: BoundPort, level: FailureLog.Level.Info);
                return;
            }

            bool current;
            bool routed = true;
            bool replied = false;
            lock (_gate)
            {
                current = ReferenceEquals(_session, session) && !session.IsRetired;
                if (current)
                {
                    session.Touch();
                    switch (frame)
                    {
                        case StatusFrame status:
                            status.SourceGeneration = session.Generation;
                            // The worker and the pause handler both publish status. An older
                            // running frame must not replace a receipt or a terminal result.
                            if (session.ConditionalId == status.Id && session.ConditionalStatus is { } prior &&
                                status is { Phase: "running", TerminalOutcome: "" } &&
                                (!string.IsNullOrEmpty(prior.TerminalOutcome) ||
                                 prior.PauseRevision is long confirmed && status.PauseRevision is long observed &&
                                 (observed < confirmed || observed == confirmed && status.Paused != prior.Paused))) break;
                            session.LastStatus = status;
                            if (session.ConditionalId != null && session.ConditionalId == status.Id &&
                                string.IsNullOrEmpty(session.ConditionalStatus?.TerminalOutcome) &&
                                string.Equals(status.AgentUser, _slug, StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(status.Machine, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
                                session.ConditionalStatus = status;
                            if (!string.IsNullOrEmpty(status.TerminalOutcome) &&
                                session.RawArchive is { } statusArchive && statusArchive.Command == status.Id &&
                                statusArchive.Generation == session.Generation)
                                statusArchive.RequestCloseAfterGrace();
                            routed = _statuses.Writer.TryWrite(status);
                            break;
                        case RawLogFrame raw:
                            // No route into ordinary logs, model projection or screenshot logic.
                            if (session.RawArchive is { } archive && archive.Command == raw.Id && session.RawLogV1)
                            {
                                if (raw.Kind == "command_end" && raw.Tail == 0 && raw.Seq == 0 && raw.File == 0 &&
                                    raw.Offset == 0 && raw.Name == "" && raw.Data == "")
                                    archive.Close(raw.Complete ? "capture_ended" : "capture_delivery_partial");
                                else archive.Offer(new RawLogArchive.Block(raw.Tail, raw.Seq, raw.Kind, raw.File,
                                    raw.Offset, raw.Name, raw.Data, raw.Complete));
                            }
                            break;
                        case LogFrame log:
                            log.WorkspaceSource = session.Generation;
                            if (log.CaptureTail != 0) log.CaptureConnectionGeneration = session.Generation;
                            routed = _logs.Writer.TryWrite(log);
                            break;
                        case StatsFrame stats:
                            routed = _stats.Writer.TryWrite(stats);
                            break;
                        case ShotFrame shot:
                            shot.WorkspaceSource = session.Generation;
                            routed = _shots.Writer.TryWrite(shot);
                            break;
                        case McpReplyFrame reply:
                            replied = session.PendingMcp.TryRemove(reply.Id, out var waiter) && waiter.TrySetResult(reply);
                            break;
                        case TaskStallReplyFrame answer:
                            if (session.StallReplies.TryGetValue(answer.RequestId, out var pending) &&
                                pending.Frame.Id == answer.Id && pending.Frame.AttemptId == answer.AttemptId && pending.Frame.Index == answer.Index)
                                pending.Reply.TrySetResult(answer.Result);
                            break;
                        case AckFrame ack:
                            session.LastAck = ack;
                            if (session.ConditionalId != null && session.ConditionalId == ack.Id)
                                session.ConditionalAck ??= ack;
                            if (!ack.Ok && session.RawArchive is { } rejectedArchive &&
                                rejectedArchive.Command == ack.Id && rejectedArchive.Generation == session.Generation)
                                rejectedArchive.Close("command_rejected");
                            break;
                    }
                }
            }
            if (!current)
            {
                FailureLog.Write("agent-server.retired-frame-ignored", correlation: session.Id, code: session.Pid,
                    level: FailureLog.Level.Info);
                return;
            }
            if (!routed)
            {
                FailureLog.Write("agent-server.route-frame", correlation: frame.Id, code: BoundPort);
                return;
            }

            switch (frame)
            {
                case StatusFrame or LogFrame or RawLogFrame or StatsFrame or ShotFrame or TaskStallReplyFrame:
                    break;
                case McpReplyFrame mcpReply:
                    if (!replied) FailureLog.Write("agent-server.request-reply-unmatched", correlation: mcpReply.Id,
                        code: BoundPort, level: FailureLog.Level.Info);
                    else if (!mcpReply.Ok) FailureLog.Write("agent-server.request-rejected", correlation: mcpReply.Id, code: BoundPort);
                    break;
                case PingFrame ping:
                    if (string.Equals(ping.Type, AgentMessageTypes.Ping, StringComparison.Ordinal))
                    {
                        try { session.Send(new PingFrame { Type = AgentMessageTypes.Pong, T = ping.T }); }
                        catch (SessionRetiredException) {
                            if (FailureLog.HandledRouteTraceEnabled)
                                FailureLog.Write("catch-route.normal.agent-session-server.read-loop-async.c57cf1e8", handledRoute: true);
                            return;
                        }
                        catch (Exception error)
                        {
                            FailureLog.Write("agent-server.send-pong", error, session.Id, session.Pid);
                            return;
                        }
                    }
                    break;
                case AckFrame ack:
                    Trace("master_ack", ack.Id, 0, ack.Ok ? 1 : 0, 0);
                    if (!ack.Ok)
                    {
                        FailureLog.Write("agent-server.command-rejected", correlation: ack.Id, code: session.Pid);
                        Log("代理拒收了任务指令，请查看代理对应指令的日志。", session.Id);
                    }
                    break;
                case ByeFrame:
                    // The agent announces an intended logoff before Windows accepts it.
                    // Keep reading the result and any remaining terminal frames until EOF.
                    FailureLog.Write("agent-server.peer-bye", correlation: session.Id, code: session.Pid, level: FailureLog.Level.Info);
                    break;
                default:
                    FailureLog.Write("agent-server.unexpected-frame", correlation: session.Id, code: BoundPort,
                        level: FailureLog.Level.Warning);
                    break;
            }
        }
    }

    private bool IsCoolingDown()
    {
        lock (_gate)
            return _cooldownStarted is { } started && Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(30);
    }

    private void RegisterAuthFailure(string correlation)
    {
        lock (_gate)
        {
            if (++_authFailures < 3) return;
            _cooldownStarted = Stopwatch.GetTimestamp();
            _authFailures = 0;
        }
        FailureLog.Write("agent-server.auth-cooldown-started", correlation: correlation, code: BoundPort, observations: 3);
        Log($"{_slug} 代理认证连续失败 3 次，冷却 30 秒。诊断编号 {correlation}。", correlation);
    }

    /// <summary>读完在途帧再拒绝，避免关闭 socket 时因未读入站数据发 RST。</summary>
    private async Task DrainPendingFrameAsync(AgentFrameReader reader, CancellationToken token, string correlation)
    {
        try
        {
            _ = await reader.ReadFrameAsync(token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // 客户端不按协议补发 hello 时仍然尝试返回拒绝。
            FailureLog.Write("agent-server.drain-before-reject", error, correlation, BoundPort, level: FailureLog.Level.Warning);
        }
    }

    private static async Task RejectAsync(AgentFrameWriter writer, string reason)
    {
        writer.Write(new HelloRejectFrame { Reason = reason });
        await Task.CompletedTask.ConfigureAwait(false);
    }

    public bool SendCommand(CommandFrame command) => SendCommand(command, out _);

    public bool SendCommand(CommandFrame command, out string error, string? expectedGeneration = null)
    {
        error = string.Empty;
        var started = Stopwatch.GetTimestamp();
        var session = _session;
        Trace("master_send", command.Id, 0, session?.Pid ?? 0, 0);
        if (session is null || !session.IsFresh || (expectedGeneration != null && session.Generation != expectedGeneration))
        {
            error = $"{_slug} 的代理未连接。";
            Log($"无法下发指令：{error}", command.Id);
            FailureLog.Write(session is null ? "agent-server.command-offline" : "agent-server.command-session-stale",
                correlation: command.Id, code: session?.Pid);
            Trace("master_blocked", command.Id, 0, 1, Elapsed(started));
            return false;
        }
        if (command.Tasks.Exists(task => task.HasEnabledSubtasks)
            && (!string.Equals(session.Implementation, "rust", StringComparison.OrdinalIgnoreCase)
                || !Version.TryParse(session.Version, out var version) || version < new Version(3, 0, 4)))
        {
            error = "目标通道的代理不支持子任务。请部署 Rust 代理 3.0.4 或更高版本后重连。";
            FailureLog.Write("agent-server.command-subtasks-unsupported", correlation: command.Id, code: session.Pid);
            Trace("master_blocked", command.Id, 0, 2, Elapsed(started));
            return false;
        }
        // Archive setup is advisory only. The negotiated feature never gates command delivery.
        command.RawLogV1 = false;
        RawLogArchivePump? commandArchive = null;
        if (_rawArchiveRoot is not null && _rawArchiveTag is not null && command.Tasks.Exists(task => task.ExternalLogActive))
        {
            lock (_gate)
            {
                if (ReferenceEquals(_session, session) && !session.IsRetired &&
                    session.RawArchive?.Command != command.Id)
                {
                    session.RawArchive?.Close("command_replaced");
                    try
                    {
                        session.RawArchive = new(_rawArchiveRoot, _rawArchiveTag, command.Id, session.Generation, session.RawLogV1);
                        command.RawLogV1 = session.RawLogV1;
                    }
                    catch (Exception)
                    {
                        session.RawArchive = null;
                        FailureLog.Write("raw-log-archive.start-failed", correlation: command.Id, localOnly: true);
                    }
                }
                else if (session.RawArchive?.Command == command.Id)
                    command.RawLogV1 = session.RawLogV1;
                if (session.RawArchive is { } selected && selected.Command == command.Id &&
                    selected.Generation == session.Generation)
                    commandArchive = selected;
            }
        }
        if (expectedGeneration != null)
        {
            lock (_gate)
            {
                if (!ReferenceEquals(_session, session) || !session.IsFresh || session.IsRetired)
                {
                    error = "目标代理连接已改变。";
                    return false;
                }
                // Register before the write. A fast reply may arrive before Send returns.
                session.ConditionalId = command.Id;
                session.ConditionalAck = null;
                session.ConditionalStatus = null;
            }
        }
        try { session.Send(command); }
        catch (Exception ex)
        {
            commandArchive?.Close("command_send_failed");
            Trace("master_write_failed", command.Id, 0, ex.HResult, Elapsed(started));
            FailureLog.Write("agent-server.send-command", ex, command.Id);
            throw;
        }
        Trace("master_sent", command.Id, 0, session.Pid, Elapsed(started));
        return true;
    }

    internal void EndRawLogArchive(string commandId)
    {
        lock (_gate)
        {
            if (_session is { } session && session.RawArchive is { } archive &&
                archive.Command == commandId && archive.Generation == session.Generation)
                archive.RequestCloseAfterGrace();
        }
    }

    private static long Elapsed(long started) => (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;

    private void Trace(string stage, string id, int task, long value, long elapsed)
    {
        if (id is not { Length: 12 } || !id.All(Uri.IsHexDigit)) return;
        try { _log(FormattableString.Invariant($"[{DateTimeOffset.UtcNow:O}] [diag-v1] {stage} {id} {task} {value} {elapsed} {Environment.ProcessId}")); }
        catch (Exception ex) { FailureLog.Write("agent-server.trace", ex, id); }
    }

    private void Log(string message, string? correlation = null)
    {
        try { _log(message); }
        catch (Exception error) { FailureLog.Write("agent-server.log-callback", error, correlation ?? _channelId); }
    }

    private void CompleteRequests(AgentSession session)
    {
        session.RawArchive?.Close("connection_ended");
        foreach (var pending in session.StallReplies.Values) pending.Reply.TrySetResult("unknown");
        foreach (var (id, _) in session.PendingMcp)
        {
            if (!session.PendingMcp.TryRemove(id, out var waiter)) continue;
            FailureLog.Write("agent-server.request-disconnected", correlation: id, code: session.Pid);
            waiter.TrySetResult(new McpReplyFrame { Id = id, Ok = false, Error = "会话代理连接已断开" });
        }
    }

    internal async Task<bool> ProbeTaskStallAsync(string generation)
    {
        if (_session is not { IsFresh: true } session || session.Generation != generation) return false;
        if (session.SupportsTaskStall is { } known) return known;
        var reply = await CallMcpAsync(generation, new McpCallFrame { Op = "task_stall_capabilities" },
            TimeSpan.FromSeconds(3), CancellationToken.None).ConfigureAwait(false);
        return (session.SupportsTaskStall = reply.Ok && reply.Data == "task_stall_v1" && IsCurrent(session)).Value;
    }

    internal async Task<string> RequestTaskStallAsync(string generation, TaskStallFailFrame frame, CancellationToken cancellation, Func<bool>? stillValid = null)
    {
        if (_session is not { IsFresh: true, SupportsTaskStall: true } s || s.Generation != generation) return "not_sent";
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!s.StallReplies.TryAdd(frame.RequestId, (frame, tcs))) return "unknown";
        try
        {
            if (!IsCurrent(s) || cancellation.IsCancellationRequested) return "not_sent";
            if (!await s.SendAsync(frame, () => IsCurrent(s) && !cancellation.IsCancellationRequested && (stillValid?.Invoke() ?? true),
                cancellation).ConfigureAwait(false)) return "not_sent";
            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(3), cancellation).ConfigureAwait(false);
        }
        catch (Exception ex) { FailureLog.Write("agent-server.stall-delivery-uncertain", ex, frame.Id); return "unknown"; }
        finally { s.StallReplies.TryRemove(frame.RequestId, out _); }
    }

    public bool SendStop(string id, bool emergency, bool stopScriptOnly = false)
    {
        var session = _session;
        if (session is null || !session.IsFresh)
        {
            FailureLog.Write("agent-server.stop-offline", correlation: id);
            return false;
        }
        return SendStopTo(session, id, emergency, stopScriptOnly);
    }

    internal bool SendConditionalStop(string generation, string id, bool scriptOnly = false)
    {
        var session = _session;
        if (session is not { IsFresh: true, ConditionalQueueTerminal: true, Implementation: "rust" }) return false;
        // A reconnect may stop the original command only if the authenticated
        // Rust agent claims it in Hello. This is not evidence of cancellation.
        if (session.Generation != generation && session.ActiveCommandId != id) return false;
        if (scriptOnly && session.Generation != generation) return false;
        return SendStopTo(session, id, emergency: !scriptOnly, stopScriptOnly: scriptOnly);
    }

    private bool SendStopTo(AgentSession session, string id, bool emergency, bool stopScriptOnly = false)
    {
        if (stopScriptOnly && !emergency && (session.Implementation != "rust" ||
            !Version.TryParse(session.Version, out var agent) || agent < new Version(3, 2, 29))) return false;
        try { session.Send(new StopFrame { Id = id, Emergency = emergency, StopScriptOnly = stopScriptOnly && !emergency }); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            FailureLog.Write("agent-server.send-stop", ex, id);
            return false;
        }
        Trace("master_stop", id, stopScriptOnly && !emergency ? 1 : 0, emergency ? 1 : 0, 0);
        return true;
    }

    public bool SupportsPause => _session is { IsFresh: true, SupportsPause: true };

    public bool SendPause(string id, bool paused) => WritePause(id, paused);

    // Both gateways use the same frame writer. The workspace path pins the original
    // connection and rechecks its command after waiting for the writer lock.
    internal bool WritePause(string id, bool paused, string? generation = null, long? revision = null,
        CancellationToken stop = default)
    {
        var session = _session;
        if (session is not { IsFresh: true, SupportsPause: true } ||
            (generation == null) != (revision == null) || generation != null && generation != session.Generation)
        {
            FailureLog.Write("agent-server.pause-unavailable", correlation: id);
            return false;
        }
        bool Current()
        {
            if (generation == null) return true;
            var (ack, status) = ReadConditionalResult(generation, id);
            return revision is > 0 && ack is { Ok: true } && ack.Id == id &&
                status is { Phase: "running", TerminalOutcome: "", Paused: bool previous } &&
                previous != paused && status.Id == id && status.SourceGeneration == generation &&
                status.PauseRevision == revision - 1 && ReferenceEquals(status, session.LastStatus);
        }
        try { session.Send(new SetPausedFrame { Id = id, Paused = paused, PauseRevision = revision }, stop, Current); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            FailureLog.Write("agent-server.send-pause", ex, id);
            return false;
        }
        return true;
    }

    internal const string MinimumModelLogErrorCaptureVersion = "3.2.8";

    internal bool SupportsModelLogErrorCapture => _session is { IsFresh: true } session &&
        session.Implementation == "rust" && AgentVersionInfo.IsAtLeast(session.Version, MinimumModelLogErrorCaptureVersion);

    internal bool SendLogErrorCapture(string id, string task, string captureId, ulong tailToken, string? connectionGeneration)
    {
        if (tailToken == 0) return false;
        if (_session is not { IsFresh: true } session)
        {
            FailureLog.Write("agent-server.error-capture-offline", correlation: id, level: FailureLog.Level.Warning);
            return false;
        }
        if (session.Generation != connectionGeneration)
        {
            FailureLog.Write("agent-server.error-capture-connection-changed", correlation: id, code: session.Pid, level: FailureLog.Level.Info);
            return false;
        }
        if (session.Implementation != "rust" || !AgentVersionInfo.IsAtLeast(session.Version, MinimumModelLogErrorCaptureVersion))
        {
            FailureLog.Write("agent-server.error-capture-unsupported", correlation: id, code: session.Pid, level: FailureLog.Level.Warning);
            return false;
        }
        try { session.Send(new CaptureLogErrorFrame { Id = id, TaskName = task, CaptureId = captureId, TailToken = tailToken }); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            FailureLog.Write("agent-server.send-error-capture", ex, id);
            return false;
        }
        return true;
    }

    private const string WindowCaptureCapability = "window_capture_v1";
    internal const string MinimumRelativeMouseVersion = "3.2.20";
    public bool SupportsMcpDesktop => _session is { IsFresh: true, SupportsMcpDesktop: true };
    public bool SupportsRelativeMouse => _session is { IsFresh: true } session &&
        string.Equals(session.Implementation, "rust", StringComparison.OrdinalIgnoreCase) &&
        AgentVersionInfo.IsAtLeast(session.Version, MinimumRelativeMouseVersion);

    public bool SendRelativeMouse(int dx, int dy, int downMask = 0, int upMask = 0, int wheel = 0, bool releaseAll = false,
        string? expectedGeneration = null)
    {
        if (_session is not { IsFresh: true } session ||
            (expectedGeneration != null && session.Generation != expectedGeneration) ||
            !string.Equals(session.Implementation, "rust", StringComparison.OrdinalIgnoreCase) ||
            !AgentVersionInfo.IsAtLeast(session.Version, MinimumRelativeMouseVersion))
        {
            return false;
        }

        dx = Math.Clamp(dx, -10_000, 10_000);
        dy = Math.Clamp(dy, -10_000, 10_000);
        wheel = Math.Clamp(wheel, -2_880, 2_880);
        downMask &= 0x1F;
        upMask &= 0x1F;
        if (!releaseAll && dx == 0 && dy == 0 && downMask == 0 && upMask == 0 && wheel == 0)
        {
            return true;
        }

        try
        {
            session.Send(new RelMouseFrame
            {
                Dx = releaseAll ? 0 : dx,
                Dy = releaseAll ? 0 : dy,
                Down = releaseAll ? 0 : downMask,
                Up = releaseAll ? 0 : upMask,
                Wheel = releaseAll ? 0 : wheel,
                ReleaseAll = releaseAll,
            });
            return true;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            FailureLog.Write("agent-server.send-rel-mouse", ex, session.Id, session.Pid, FailureLog.Level.Warning);
            return false;
        }
    }

    public Task<McpReplyFrame> CallMcpAsync(McpCallFrame call, TimeSpan timeout, CancellationToken cancellation)
    {
        if (_session is { IsFresh: true } session) return CallMcpAsync(session, call, timeout, cancellation);
        if (string.IsNullOrEmpty(call.Id)) call.Id = Guid.NewGuid().ToString("N")[..12];
        FailureLog.Write("agent-server.request-offline", correlation: call.Id, code: BoundPort);
        return Task.FromResult(new McpReplyFrame { Id = call.Id, Ok = false, Error = $"{_slug} 会话代理未连接" });
    }

    internal async Task<(McpReplyFrame Reply, string? Generation)> CaptureWindowAsync(string processExe, CancellationToken cancellation)
    {
        var request = new McpCallFrame { Id = Guid.NewGuid().ToString("N")[..12], Op = "observe_window", ProcessExe = processExe };
        if (_session is not { IsFresh: true } session)
            return Reject("agent-server.window-capture-offline", $"{_slug} 会话代理未连接", request.Id);
        if (!session.SupportsMcpDesktop)
            return Reject("agent-server.window-capture-unsupported", "当前代理不支持窗口取帧，请部署新版 Rust 代理", request.Id);
        if (!await TryEnterWindowGateAsync(session.WindowCaptureGate, cancellation, "agent-server.window-capture-cancelled", request.Id).ConfigureAwait(false))
            return Reject("agent-server.window-capture-busy", "此通道正在采集窗口，请等待当前请求结束", request.Id);
        try
        {
            if (!session.WindowCaptureNegotiated)
            {
                var capability = await CallMcpAsync(session, new McpCallFrame { Op = "window_capabilities" }, TimeSpan.FromSeconds(5), cancellation).ConfigureAwait(false);
                if (!IsCurrent(session)) return Replaced(capability.Id);
                if (!capability.Ok || capability.Data != WindowCaptureCapability)
                {
                    if (capability.Ok) FailureLog.Write("agent-server.window-capture-capability-mismatch", correlation: capability.Id,
                        level: FailureLog.Level.Warning);
                    return (new McpReplyFrame { Id = capability.Id, Error = $"未协商到窗口取帧能力（{capability.Error}），请检查连接或部署新版 Rust 代理" }, null);
                }
                session.WindowCaptureNegotiated = true;
            }
            var reply = await CallMcpAsync(session, request, TimeSpan.FromSeconds(5), cancellation).ConfigureAwait(false);
            return IsCurrent(session) ? (reply, session.Generation) : Replaced(request.Id);
        }
        finally { session.WindowCaptureGate.Release(); }

        static (McpReplyFrame, string?) Replaced(string id) =>
            Reject("agent-server.window-capture-replaced", "窗口取帧期间代理连接已更换或已断开", id);

        static (McpReplyFrame, string?) Reject(string stage, string message, string id)
        {
            FailureLog.Write(stage, correlation: id, level: FailureLog.Level.Warning);
            return (new McpReplyFrame { Id = id, Error = message }, null);
        }
    }

    // A newly started Rust agent has no cached status before its first command.
    internal bool IsUnusedSession(string generation) => _session is { IsFresh: true } session &&
        session.Generation == generation && session.LastStatus == null && session.LastAck == null &&
        string.IsNullOrEmpty(session.ActiveCommandId) && string.IsNullOrEmpty(session.LastCommandId) &&
        string.IsNullOrEmpty(session.LastPhase);

    internal bool SupportsWorkspaceCleanup(string generation) =>
        _session is { IsFresh: true, WorkspaceCleanupV1: true, Implementation: "rust" } peer &&
        peer.Generation == generation && Version.TryParse(peer.Version, out var version) && version >= new Version(3, 2, 36);

    internal bool SupportsWorkspaceReplay(string generation) =>
        _session is { IsFresh: true, WorkspaceReplayV1: true, Implementation: "rust" } peer &&
        peer.Generation == generation && Version.TryParse(peer.Version, out var version) && version >= new Version(3, 2, 35);

    internal bool SupportsConditionalTerminal => _session is { IsFresh: true, ConditionalQueueTerminal: true };

    internal AckFrame? ReadConditionalAck(string generation, string id)
    {
        var session = _session;
        if (session is not { IsFresh: true, ConditionalQueueTerminal: true } || session.Generation != generation)
            return null;
        return session.LastAck is { } ack && ack.Id == id ? ack : null;
    }

    internal (AckFrame? Ack, StatusFrame? Status) ReadConditionalResult(string generation, string id)
    {
        lock (_gate)
        {
            if (_session is not { IsFresh: true, ConditionalQueueTerminal: true } session ||
                session.Generation != generation || session.ConditionalId != id) return default;
            return (session.ConditionalAck, session.ConditionalStatus);
        }
    }

    internal string? CurrentGeneration => _session is { IsFresh: true } session ? session.Generation : null;

    internal int? CurrentWindowsSession(string? generation) =>
        _session is { IsFresh: true, WindowsSession: > 0 } current && current.Generation == generation ? current.WindowsSession : null;

    internal bool HasFrameDiagnostics(string generation) => _session is { IsFresh: true } session &&
        session.Generation == generation && session.Extensions?.FrameDiagnostics == true;

    internal bool HasInputFence(string generation, int epoch, long sequence) =>
        _session is { IsFresh: true } session && session.Generation == generation &&
        Volatile.Read(ref session.WindowInputStopEpoch) == epoch &&
        (session.LastMove is { } move && move.Sequence == sequence && move.Epoch == epoch ||
         session.LastRelease is { } release && release.Sequence == sequence && release.Epoch == epoch);

    internal bool IsCurrentGeneration(string? generation) =>
        generation is not null && _session is { IsFresh: true } session && session.Generation == generation;

    internal Task<McpReplyFrame> CallMcpAsync(string generation, McpCallFrame call, TimeSpan timeout,
        CancellationToken cancellation, Func<bool>? canSend = null, AgentWriteProgress? progress = null) =>
        _session is { IsFresh: true } session && session.Generation == generation
            ? CallMcpAsync(session, call, timeout, cancellation, canSend, progress: progress)
            : Task.FromResult(new McpReplyFrame { Id = call.Id, Error = "会话代理连接已变更" });

    internal bool MatchesWindowSession(uint id) => _session is { IsFresh: true } s && s.WindowsSession == id;
    internal bool IndependentInput(string generation, string? binding) => binding != null &&
        _session is { IsFresh: true } s && s.Generation == generation && s.V2Binding == binding;

    internal int? CaptureEpoch(string generation) =>
        _session is { IsFresh: true } session && session.Generation == generation
            ? Volatile.Read(ref session.WindowInputStopEpoch) : null;

    internal int? VideoEpoch(string generation) =>
        _session is { IsFresh: true } session && session.Generation == generation
            ? Volatile.Read(ref session.WindowVideoStopEpoch) : null;

    internal void RevokeCaptures()
    {
        lock (_gate)
        {
            if (_session is not { } session) return;
            Interlocked.Increment(ref session.WindowVideoStopEpoch);
            Interlocked.Increment(ref session.WindowInputStopEpoch);
        }
    }

    internal bool TryRevokeCaptures(string generation, int epoch)
    {
        lock (_gate)
        {
            if (CaptureEpoch(generation) != epoch) return false;
            RevokeCaptures();
            return true;
        }
    }

    // Only initiate the JSONL delimiter under the generation gate; never await I/O here.
    internal ValueTask CommitObservation(string generation, int epoch, Func<ValueTask> beginWrite)
    {
        lock (_gate)
        {
            if (CaptureEpoch(generation) != epoch) throw new InvalidOperationException("窗口取帧已撤销");
            return beginWrite();
        }
    }

    // Only the verified read-only publisher bypasses WindowCaptureGate. No per-frame RPC.
    internal async Task StartWindowVideoAsync(string generation, int epoch, string exe,
        string binding, string first, string second, int width, int height, CancellationToken cancellation)
    {
        bool Current() => VideoEpoch(generation) == epoch;
        if (!Current()) throw new InvalidOperationException("视频源已停止");
        var call = new McpCallFrame { Op = "gpu_video_start_v1", ProcessExe = exe, Key = binding, Text = first + "|" + second,
            Width = width, Height = height };
        var reply = await CallMcpAsync(generation, call, TimeSpan.FromSeconds(4), cancellation, Current).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        if (!Current() || !reply.Ok || reply.Data != "window_publisher_v1" || reply.WindowBinding != null || reply.FrameSeq != 0)
            throw new InvalidOperationException("窗口视频发布未就绪，请更新代理并重连");
    }

    internal async Task StopWindowVideoAsync(string generation, string exe, string binding, string slot, bool requireReceipt = false)
    {
        if (!requireReceipt && !IsCurrentGeneration(generation)) return;
        var call = new McpCallFrame { Op = "gpu_video_stop", ProcessExe = exe, Key = binding, Text = slot };
        var reply = await CallMcpAsync(generation, call, TimeSpan.FromSeconds(1), CancellationToken.None,
            () => IsCurrentGeneration(generation)).ConfigureAwait(false);
        if (!reply.Ok || reply.Data != "stopped")
            throw new InvalidOperationException("无法确认只读视频采集已停止");
    }

    internal async Task ReleaseWindowVideoAsync(string generation, string exe, string binding, bool requireReceipt = false)
    {
        if (!requireReceipt && !IsCurrentGeneration(generation)) return;
        var call = new McpCallFrame { Op = "gpu_video_release", ProcessExe = exe, Key = binding };
        var reply = await CallMcpAsync(generation, call, TimeSpan.FromSeconds(1), CancellationToken.None,
            () => IsCurrentGeneration(generation)).ConfigureAwait(false);
        if (!reply.Ok || reply.Data != "released")
            throw new InvalidOperationException("无法确认只读视频绑定已释放");
    }

    internal sealed class CaptureUnconfirmedException : InvalidOperationException { }

    internal sealed class SkyCaptureException(bool copy) : InvalidOperationException("Skydive capture failed")
    {
        internal bool Copy { get; } = copy;
    }

    // gpu_info is the capability probe and size negotiation. Never retry via an
    // older screenshot opcode, even when the peer does not recognize this one.
    internal async Task<(McpReplyFrame Reply, string Generation, int Epoch)> CaptureGpuAsync(
        McpCallFrame call, string? expectedGeneration, CancellationToken cancellation, int? expectedEpoch = null,
        FrameTimings? timings = null, Action<McpReplyFrame>? validateReply = null, bool drainObservation = false)
    {
        if (string.IsNullOrEmpty(call.Id)) call.Id = Guid.NewGuid().ToString("N")[..12];
        if (_session is not { IsFresh: true, SupportsMcpDesktop: true } session ||
            (expectedGeneration is not null && session.Generation != expectedGeneration))
            throw Reject("agent-server.gpu-unavailable", "显存取帧连接不可用或已换代");
        var epoch = Volatile.Read(ref session.WindowInputStopEpoch);
        if (expectedEpoch.HasValue && expectedEpoch != epoch) throw Reject("agent-server.gpu-revoked", "取帧已停止");
        using (new FrameTimings.Span(timings, FrameTimings.Stage.CaptureGate))
        {
            try
            {
                if (!await session.WindowCaptureGate.WaitAsync(1500, cancellation).ConfigureAwait(false))
                    throw Reject("agent-server.gpu-gate-timeout", "此通道正在取帧");
            }
            catch (OperationCanceledException error)
            {
                FailureLog.Write("agent-server.gpu-gate-cancelled", error, call.Id, BoundPort, FailureLog.Level.Info);
                throw;
            }
        }
        try
        {
            if (call.Diagnostics && (session.Extensions?.FrameDiagnostics != true || call.Op is not ("gpu_control" or "gpu_v2_read")))
                throw Reject("agent-server.frame-diagnostics-unavailable", "WINDOW_DIAGNOSTICS_UNAVAILABLE");
            call.FrameTiming = timings != null || call.Diagnostics;
            var confirm = call.Op is "gpu_confirm" or "gpu_v2_confirm";
            var move = session.LastMove;
            var fence = call.AfterInputSequence is long n ? (move?.Sequence == n ? move : session.LastRelease) : null;
            if (call.AfterInputSequence is long seq && (fence == null || fence.Sequence != seq || fence.Epoch != epoch ||
                (call.Op is "gpu_png" or "gpu_v2_png" && call.Button != fence.Lease)))
                throw Reject("agent-server.input-fence-invalid", "WINDOW_INPUT_FENCE_INVALID");
            bool Valid() => epoch == Volatile.Read(ref session.WindowInputStopEpoch) && IsCurrent(session)
                && (fence == null || ReferenceEquals(fence, session.LastRelease) || ReferenceEquals(fence, session.LastMove));
            McpReplyFrame reply;
            var rpcStart = call.Diagnostics ? Stopwatch.GetTimestamp() : 0;
            using (new FrameTimings.Span(timings, confirm ? FrameTimings.Stage.ConfirmRpc : FrameTimings.Stage.CaptureRpc))
            {
                // Skydive may revoke a read mid-flight. Cancel before the write, but keep the capture
                // gate and reply registration until the read settles. Never deliver a revoked frame.
                if (drainObservation)
                {
                    if (!(call.Op == "gpu_v2_png" || (call.Op == "gpu_v2_info" && call.Button is "observe" or "sky-window-v1" or "sky-bound-window-v1" or "sky-desktop-v1" or "sky-monitor-v1" or "sky-monitor-v2" or "sky-monitor-v3" or "sky-window-v2") ||
                        (call.Op == "gpu_video_info" && call.Button == "observe" && call.Text.Length == 32 &&
                         !string.IsNullOrEmpty(call.ProcessExe) && call.WindowInput == null && call.AfterInputSequence == null && validateReply != null) ||
                        (call.Op == "sky_window_check_v1" && call.Button == "probe" && call.ProcessExe?.Equals("WindowInputProbe.exe", StringComparison.OrdinalIgnoreCase) == true)))
                        throw new InvalidOperationException("仅允许等待只读窗口采集回包。");
                    cancellation.ThrowIfCancellationRequested();
                    reply = await CallMcpAsync(session, call, TimeSpan.FromSeconds(6), CancellationToken.None,
                        () => !cancellation.IsCancellationRequested && Valid(), releaseLateProbe: call.Op == "gpu_video_info").ConfigureAwait(false);
                    if (reply.DeliveryUncertain) throw new CaptureUnconfirmedException();
                    if (reply.Ok && (call.Op == "gpu_video_info" ||
                        (call.Op == "gpu_v2_info" && call.Button != "observe" && validateReply != null)))
                    {
                        // Each successful probe owns one reservation. Hand off only its
                        // binding for cleanup, even if cancellation won the race.
                        validateReply!(reply);
                        validateReply = null;
                    }
                    cancellation.ThrowIfCancellationRequested();
                }
                else reply = await CallMcpAsync(session, call, TimeSpan.FromSeconds(4), cancellation, Valid).ConfigureAwait(false);
            }
            var rpcUs = call.Diagnostics ? Stopwatch.GetElapsedTime(rpcStart).Ticks / 10 : 0;
            timings?.Agent(reply.FrameTimingUs, confirm);
            if (!Valid()) throw Reject(IsCurrent(session) ? "agent-server.gpu-reply-revoked" : "agent-server.gpu-reply-replaced",
                "取帧已取消或代理已换代");
            bool adaptive = call.Button == "sky-sample-v1" && call.X == 2 && call.Y is 0 or 1;
            bool skyRead = drainObservation && call.Op == "gpu_v2_png" && (adaptive || call.Button is "sky-frame-v1" or "sky-reopen-v1") &&
                call.WindowInput == null && call.AfterInputSequence == null && !call.Diagnostics && !string.IsNullOrEmpty(call.ProcessExe);
            // Strip the private provenance tag only on the exact negotiated video request.
            if (reply.Data == "sky_frame_stale_v1" || reply.Data?.StartsWith("sky_sample_v1:", StringComparison.Ordinal) == true)
            {
                if (!skyRead || !adaptive || !reply.Ok || reply.Error.Length != 0 || reply.Id != call.Id || reply.DeliveryUncertain ||
                    reply.WindowBinding != null || validateReply != null || reply.FrameTimingUs != null)
                    throw Reject("agent-server.sky-sample-invalid", "复采回执与请求不符");
                if (reply.Data == "sky_frame_stale_v1") reply.Data = "sky_frame_idle_v1";
                else
                {
                    var sampleTicks = reply.FrameSeq.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    if (reply.FrameSeq <= 0 || reply.Data != "sky_sample_v1:" + sampleTicks || reply.CapturedAtMs <= 0 ||
                        reply.Width != call.Width || reply.Height != call.Height || reply.Width <= 0 || reply.Height <= 0 ||
                        reply.SourceWidth != reply.Width || reply.SourceHeight != reply.Height)
                        throw Reject("agent-server.sky-sample-invalid", "复采帧尺寸或序号无效");
                    reply.Data = sampleTicks;
                    reply.SkySampled = true;
                }
            }
            if (reply.Data?.StartsWith("sky_unwritten_v1:", StringComparison.Ordinal) == true)
            {
                if (!skyRead || call.Button != "sky-frame-v1" || call.X != 2 || call.Delta <= 0 || call.ProcessExe != "Yomori.SessionDesktop" ||
                    !call.Key.StartsWith("sky3:", StringComparison.Ordinal) || !reply.Ok || reply.Error.Length != 0 || reply.DeliveryUncertain ||
                    reply.Id != call.Id || reply.WindowBinding != null || reply.FrameSeq != 0 || reply.Width != 0 || reply.Height != 0 ||
                    reply.SourceWidth != 0 || reply.SourceHeight != 0 || reply.FrameTimingUs != null || validateReply != null ||
                    reply.Data != FormattableString.Invariant($"sky_unwritten_v1:{call.Delta}"))
                    throw Reject("agent-server.sky-unwritten-invalid", "未写入回执不匹配");
                session.V2Binding = null;
                return (reply, session.Generation, epoch);
            }
            if (reply.Data == "sky_poll_unwritten_v1")
            {
                if (!skyRead || !adaptive || call.EndX != 1 || call.Y != 1 || call.Delta != 0 || !reply.Ok ||
                    reply.Error.Length != 0 || reply.DeliveryUncertain || reply.Id != call.Id || reply.WindowBinding != null ||
                    reply.FrameSeq != 0 || reply.Width != 0 || reply.Height != 0 || reply.SourceWidth != 0 ||
                    reply.SourceHeight != 0 || reply.FrameTimingUs != null || validateReply != null)
                    throw Reject("agent-server.sky-poll-invalid", "短采样未写入回执不匹配");
                return (reply, session.Generation, epoch);
            }
            if (reply.Data == "sky_frame_idle_v1")
            {
                if (!skyRead || !reply.Ok || reply.Error.Length != 0 || reply.DeliveryUncertain || reply.Id != call.Id ||
                    reply.WindowBinding != null || reply.FrameSeq != 0 || reply.Width != 0 || reply.Height != 0 ||
                    reply.SourceWidth != 0 || reply.SourceHeight != 0 || validateReply != null)
                    throw Reject("agent-server.sky-idle-invalid", "无效的采集空闲回执");
                session.V2Binding = null;
                return (reply, session.Generation, epoch);
            }
            if (skyRead && !reply.Ok) throw new SkyCaptureException(reply.Error == "SKY_COPY_FAILED");
            if (!reply.Ok) throw new InvalidOperationException($"显存取帧失败，请核对代理版本和窗口：{reply.Error}");
            if (call.Diagnostics)
            {
                var fields = InputDetails(reply.Data);
                if (fields == null || !fields.TryGetValue("source", out var source) || source.ValueKind != JsonValueKind.String ||
                    source.GetString() != reply.FrameSeq.ToString(System.Globalization.CultureInfo.InvariantCulture) || reply.WindowBinding != null)
                    throw Reject("agent-server.frame-diagnostics-invalid", "WINDOW_DIAGNOSTICS_INVALID");
                reply.Data = source.GetString()!;
                long? Stage(int i) => reply.FrameTimingUs is { Length: 5 } t && t[i] is >= 0 ? t[i] : null;
                reply.FrameDiagnostics = new()
                {
                    ["capture_rpc_us"] = rpcUs, ["queue_us"] = Stage(0), ["agent_work_us"] = Stage(1),
                    ["capture_wait_us"] = Stage(2), ["clock_us"] = Stage(3), ["copy_submit_us"] = Stage(4),
                    ["source_to_dequeue_us"] = fields.TryGetValue("source_to_dequeue_us", out var age) && age.ValueKind == JsonValueKind.Number && age.TryGetInt64(out var us) && us >= 0 ? us : null,
                    ["input_to_source_us"] = fence == null || reply.FrameSeq <= fence.Ticks ? null : (reply.FrameSeq - fence.Ticks) / 10,
                };
            }
            if (fence != null && (!long.TryParse(reply.Data, out var ticks) || ticks <= fence.Ticks ||
                (confirm ? reply.Data != call.Key || reply.WindowBinding != fence.Binding : reply.WindowBinding != null)))
                throw Reject("agent-server.input-frame-mismatch", "WINDOW_INPUT_FRAME_MISMATCH");
            validateReply?.Invoke(reply);
            if (validateReply is not null && !Valid())
                throw Reject("agent-server.gpu-validation-retired", "取帧已取消或代理已换代");
            if (confirm) session.V2Binding = call.Op == "gpu_v2_confirm" && reply.WindowBinding != "monitor-only" &&
                reply.WindowBinding?.StartsWith("desk3:", StringComparison.Ordinal) != true ? reply.WindowBinding : null;
            if (call.Op == "gpu_v2_info") session.V2Available = true;
            // The probe is serialized with activation. Its control epoch guards the
            // RPC above; only a continuous source lives in the video epoch domain.
            return (reply, session.Generation, call.Op == "gpu_video_info"
                ? Volatile.Read(ref session.WindowVideoStopEpoch) : epoch);
        }
        finally { session.WindowCaptureGate.Release(); }

        InvalidOperationException Reject(string operation, string message)
        {
            FailureLog.Write(operation, correlation: call.Id, code: BoundPort, level: FailureLog.Level.Warning);
            return new InvalidOperationException(message);
        }
    }

    private sealed record InputRelease(long Sequence, long Ticks, string? Lease, string? Binding, int Epoch);

    internal static Dictionary<string, JsonElement>? InputDetails(string? data)
    {
        if (string.IsNullOrEmpty(data) || data.Length > 2048) return null;
        try { return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(data); }
        catch (JsonException error)
        {
            FailureLog.Write("agent-server.invalid-input-receipt", code: error.HResult,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return null;
        }
    }

    private static InputRelease? ValidateClick(McpCallFrame call, string data, int epoch)
    {
        var fields = InputDetails(data);
        JsonElement Field(string name) => fields != null && fields.TryGetValue(name, out var v) ? v : default;
        long Number(string name) => Field(name) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt64(out var v) ? v : -1;
        bool Matches(JsonElement p) => p.ValueKind == JsonValueKind.Array && p.GetArrayLength() == 2 &&
            p[0].ValueKind == JsonValueKind.Number && p[0].TryGetInt32(out var x) && x == call.X &&
            p[1].ValueKind == JsonValueKind.Number && p[1].TryGetInt32(out var y) && y == call.Y;
        var seq = Number("input_sequence");
        var ticks = Number("released_at_100ns");
        var pressed = Number("pressed_at_us");
        var elapsed = ticks / 10 - pressed;
        if (seq <= 0 || ticks <= 0 || pressed < 0 || elapsed < 0 || Number("released_at_us") != ticks / 10 ||
            Number("hold_us") < 0 || elapsed - Number("hold_us") is < 0 or > 1 ||
            Field("clock").ValueKind != JsonValueKind.String || Field("clock").GetString() != "qpc_100ns" ||
            Field("interrupted").ValueKind != JsonValueKind.False || Field("position_verified").ValueKind != JsonValueKind.True ||
            !Matches(Field("requested_position")) || !Matches(Field("actual_position"))) return null;
        return new(seq, ticks, call.WindowInput?.LeaseId, call.WindowInput?.Binding, epoch);
    }

    internal async Task<bool> AbortSupervisedAsync(string generation, int epoch, string origin, string source, string? lease)
    {
        if (CaptureEpoch(generation) != epoch || string.IsNullOrEmpty(origin) || string.IsNullOrEmpty(source)) return false;
        var reply = await CallMcpAsync(generation, new McpCallFrame { Op = "sky_abort_v2", Key = origin, Text = source,
            Button = lease ?? "" }, TimeSpan.FromSeconds(3), CancellationToken.None,
            () => CaptureEpoch(generation) == epoch).ConfigureAwait(false);
        return reply.Ok && !reply.DeliveryUncertain && reply.Data == "released" && CaptureEpoch(generation) == epoch;
    }

    internal async Task<McpReplyFrame> WindowInputAsync(string generation, McpCallFrame call, CancellationToken cancellation,
        Func<bool>? dispatchAllowed = null)
    {
        if (string.IsNullOrEmpty(call.Id)) call.Id = Guid.NewGuid().ToString("N")[..12];
        if (_session is not { IsFresh: true } session || session.Generation != generation)
            return Reject("agent-server.window-input-generation-changed", "代理连接代次已改变；请重新观察");
        var stop = call.Op == "window_input_stop";
        if (stop)
        {
            lock (_gate)
            {
                Interlocked.Increment(ref session.WindowVideoStopEpoch);
                Interlocked.Increment(ref session.WindowInputStopEpoch);
            }
            session.LastRelease = null;
            session.LastMove = null;
            if (!session.WindowInputNegotiated && !session.ActivationInFlight && !session.V2Available)
                return Reject("agent-server.window-stop-unnegotiated", "此连接尚未协商窗口输入能力；尚未派发的窗口输入已取消");
            var reply = await CallMcpAsync(session, call, TimeSpan.FromSeconds(3), cancellation, () => true).ConfigureAwait(false);
            return IsCurrent(session) ? reply : Replaced();
        }

        var epoch = Volatile.Read(ref session.WindowInputStopEpoch);
        if (!await TryEnterWindowGateAsync(session.WindowInputGate, cancellation, "agent-server.window-input-cancelled", call.Id).ConfigureAwait(false))
            return Reject("agent-server.window-input-busy", "上一项窗口输入请求尚未结束；不要并发派发");
        try
        {
            bool StillCurrent() => epoch == Volatile.Read(ref session.WindowInputStopEpoch);
            if (!session.WindowInputNegotiated)
            {
                var capability = await CallMcpAsync(session, new McpCallFrame { Op = "window_input_capabilities", Text = "window_input_v2" },
                    TimeSpan.FromSeconds(3), cancellation, StillCurrent).ConfigureAwait(false);
                if (!IsCurrent(session) || !StillCurrent())
                    return Reject("agent-server.window-input-negotiation-retired", "代理连接已更换或窗口输入已停止，未派发动作", capability.Id);
                if (capability.DeliveryUncertain)
                    return new McpReplyFrame { Id = capability.Id, Error = $"窗口输入能力探测未完成，未派发动作：{capability.Error}" };
                if (!capability.Ok || capability.Data is not ("window_input_v1" or "window_input_v2"))
                {
                    if (capability.Ok) return Reject("agent-server.window-input-capability-mismatch", "当前代理不支持窗口输入，请检查连接或部署新版代理", capability.Id);
                    return new McpReplyFrame { Id = capability.Id, Error = "当前代理不支持窗口输入，请检查连接或部署新版代理" };
                }
                session.InputV2 = capability.Data == "window_input_v2";
                session.WindowInputNegotiated = true;
            }
            var action = call.WindowInput?.Action;
            if (action == "capabilities")
            {
                if (session.InputV2 && session.Extensions == null)
                {
                    var ext = await CallMcpAsync(session, new McpCallFrame { Op = "window_input_capabilities", Text = InputExtensions.Probe },
                        TimeSpan.FromSeconds(3), cancellation, StillCurrent).ConfigureAwait(false);
                    if (!IsCurrent(session) || !StillCurrent() || ext.DeliveryUncertain)
                        return Reject("agent-server.window-extensions-retired", "扩展能力探测未完成，未派发动作");
                    session.Extensions = ext.Ok && ext.Data.StartsWith('{') ? InputExtensions.Parse(InputDetails(ext.Data)) : InputExtensions.None;
                }
                return new McpReplyFrame { Id = call.Id, Ok = true, Data = session.InputV2 ? "window_input_v2" : "window_input_v1",
                    Extensions = session.Extensions ?? InputExtensions.None };
            }
            if (call.Diagnostics && (session.Extensions?.InputDiagnostics != true || action is not ("move" or "click")))
                return Reject("agent-server.input-diagnostics-unavailable", "WINDOW_DIAGNOSTICS_UNAVAILABLE");
            if (action == "click" && !session.InputV2)
                return Reject("agent-server.click-unsupported", "当前代理不支持租约内点击，请更新代理并重新连接");
            if (session.InputV2 && action is "move" or "click") call.Text = "window_input_v2";
            if (action == "move" && session.Extensions?.MoveSync == true) call.Text = InputExtensions.Probe;
            var reply = await CallMcpAsync(session, call, TimeSpan.FromSeconds(3), cancellation,
                () => StillCurrent() && (dispatchAllowed?.Invoke() ?? true)).ConfigureAwait(false);
            if (!IsCurrent(session)) return Replaced();
            if (action == "move" && reply.Ok && StillCurrent())
            {
                session.LastMove = null;
                if (call.Text == InputExtensions.Probe)
                {
                    var fields = InputDetails(reply.Data);
                    JsonElement Get(string key) => fields != null && fields.TryGetValue(key, out var value) ? value : default;
                    long Read(string key) => Get(key) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt64(out var v) ? v : -1;
                    var sequence = Read("input_sequence");
                    var moved = Read("moved_at_100ns");
                    if (Get("move_sync_available").ValueKind == JsonValueKind.True && sequence > session.LastInputSequence &&
                        moved > 0 && moved / 10 == Read("moved_at_us") && Get("clock").ValueKind == JsonValueKind.String && Get("clock").GetString() == "qpc_100ns")
                    {
                        session.LastInputSequence = sequence;
                        session.LastMove = new(sequence, moved, call.WindowInput?.LeaseId, call.WindowInput?.Binding, epoch);
                    }
                    else if (Get("move_sync_available").ValueKind != JsonValueKind.False)
                        return Reject("agent-server.move-receipt-invalid", "移动回执不完整，不能关联后续帧；不要重放", uncertain: true);
                }
            }
            if (action == "sky_step" && reply.Ok && StillCurrent())
            {
                var fields = InputDetails(reply.Data);
                JsonElement Get(string key) => fields != null && fields.TryGetValue(key, out var v) ? v : default;
                long Read(string key) => Get(key) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt64(out var v) ? v : -1;
                var sequence = Read("input_sequence");
                var ticks = Read("released_at_100ns");
                if (sequence <= session.LastInputSequence || ticks <= 0 || Read("held") != 0 ||
                    Get("clock").ValueKind != JsonValueKind.String || Get("clock").GetString() != "qpc_100ns" ||
                    Get("dispatched").ValueKind != JsonValueKind.True || call.WindowInput?.Binding != session.V2Binding)
                    return Reject("agent-server.sky-receipt-invalid", "输入回执不完整，不可重放。", uncertain: true);
                session.LastInputSequence = sequence;
                session.LastRelease = new(sequence, ticks, call.WindowInput?.LeaseId, call.WindowInput?.Binding, epoch);
                session.LastMove = null;
            }
            var missingLease = call.WindowInput?.Action == "acquire" && reply.Ok && string.IsNullOrWhiteSpace(reply.Data);
            var release = action == "click" && reply.Ok ? ValidateClick(call, reply.Data, epoch) : null;
            var missingClick = action == "click" && reply.Ok && (release == null || release.Sequence <= session.LastInputSequence);
            if (release != null && !missingClick && StillCurrent())
            {
                session.LastInputSequence = release.Sequence;
                session.LastRelease = release;
                session.LastMove = null;
            }
            if (reply.Ok && action is "close" or "acquire" or "sky_end") session.LastMove = session.LastRelease = null;
            if (action == "click" && reply.Error is "WINDOW_RELEASE_UNCERTAIN" or "WINDOW_CLICK_UNCERTAIN" or "WINDOW_CLICK_INTERRUPTED")
            {
                session.LastRelease = null;
                session.LastMove = null;
                return new McpReplyFrame { Id = call.Id, Error = reply.Error, Data = reply.Data, DeliveryUncertain = true,
                    CleanupConfirmed = reply.Error == "WINDOW_CLICK_INTERRUPTED" };
            }
            if (!reply.DeliveryUncertain && !missingLease && !missingClick)
                return StillCurrent() || !reply.Ok ? reply : Reject("agent-server.window-input-stopped-in-flight",
                    "动作与停止并发；请确认停止回执并重新观察", uncertain: true);

            // The supervised owner performs a single scoped cleanup in its finally block.
            // Never turn an uncertain observation/acquisition into a connection-wide stop.
            if (call.WindowInput?.ControlSource != null)
                return Reject("agent-server.sky-input-uncertain", "监督输入回执未确认，不可重放。", call.Id, uncertain: true);
            session.LastRelease = null;
            session.LastMove = null;
            if (missingLease) FailureLog.Write("agent-server.window-input-missing-lease", correlation: call.Id, level: FailureLog.Level.Warning);

            // Never replay a down whose reply may have been lost. Cleanup uses only this connection.
            var cleanup = await CallMcpAsync(session, new McpCallFrame { Op = "window_input_stop" },
                TimeSpan.FromSeconds(2), CancellationToken.None, () => true).ConfigureAwait(false);
            var confirmed = cleanup.Ok && IsCurrent(session);
            FailureLog.Write(confirmed ? "agent-server.window-input-cleanup-confirmed" : "agent-server.window-input-cleanup-unconfirmed",
                correlation: call.Id, level: confirmed ? FailureLog.Level.Info : FailureLog.Level.Warning);
            var error = missingClick ? "代理未返回有效的点击回执" : missingLease ? "代理未返回 lease_id" : reply.Error;
            return new McpReplyFrame { Id = call.Id, Error = $"{error}；动作结果不确定，{(confirmed ? "已确认清理租约" : "未确认释放，等待代理本地清理")}",
                DeliveryUncertain = true, CleanupConfirmed = confirmed };
        }
        finally { session.WindowInputGate.Release(); }

        McpReplyFrame Replaced() => Reject("agent-server.window-input-replaced", "代理连接已换代；原租约释放未确认",
            uncertain: true, cleanupConfirmed: false);

        McpReplyFrame Reject(string stage, string message, string? requestId = null, bool uncertain = false, bool? cleanupConfirmed = null)
        {
            var id = requestId ?? call.Id;
            FailureLog.Write(stage, correlation: id, level: FailureLog.Level.Warning);
            return new McpReplyFrame { Id = id, Error = message, DeliveryUncertain = uncertain, CleanupConfirmed = cleanupConfirmed };
        }
    }

    private static async Task<bool> TryEnterWindowGateAsync(SemaphoreSlim gate, CancellationToken cancellation, string stage, string id)
    {
        try { return await gate.WaitAsync(0, cancellation).ConfigureAwait(false); }
        catch (OperationCanceledException error)
        {
            FailureLog.Write(stage, error, id, level: FailureLog.Level.Info);
            throw;
        }
    }

    private bool IsCurrent(AgentSession session) => ReferenceEquals(_session, session) && session.IsFresh;

    private async Task<McpReplyFrame> CallMcpAsync(AgentSession session, McpCallFrame call, TimeSpan timeout,
        CancellationToken cancellation, Func<bool>? canSend = null, bool releaseLateProbe = false, AgentWriteProgress? progress = null)
    {
        if (string.IsNullOrEmpty(call.Id)) call.Id = Guid.NewGuid().ToString("N")[..12];
        var sent = false;
        if (cancellation.IsCancellationRequested) return Cancelled();
        if (!IsCurrent(session))
        {
            FailureLog.Write("agent-server.request-connection-changed", correlation: call.Id, code: session.Pid);
            return new McpReplyFrame { Id = call.Id, Error = $"{_slug} 会话代理连接已更换或已断开" };
        }
        if (!session.SupportsMcpDesktop)
        {
            FailureLog.Write("agent-server.request-unsupported", correlation: call.Id, code: BoundPort);
            return new McpReplyFrame { Id = call.Id, Ok = false, Error = $"{_slug} 会话代理需为默认 Rust 3.1.0+（当前 {session.Implementation} {session.Version}），请在设置页重新部署代理" };
        }
        var tcs = new TaskCompletionSource<McpReplyFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool drainLate = false;
        bool current;
        bool registered;
        lock (_gate)
        {
            current = IsCurrent(session);
            registered = current && session.PendingMcp.TryAdd(call.Id, tcs);
        }
        if (!current)
        {
            FailureLog.Write("agent-server.request-connection-changed", correlation: call.Id, code: session.Pid);
            return new McpReplyFrame { Id = call.Id, Error = "会话代理连接已更换或已断开" };
        }
        if (!registered)
        {
            FailureLog.Write("agent-server.request-duplicate-id", correlation: call.Id, code: BoundPort);
            return new McpReplyFrame { Id = call.Id, Error = "重复的代理请求 ID" };
        }
        try
        {
            if (!IsCurrent(session)) throw new SessionRetiredException();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            cts.CancelAfter(timeout);
            sent = true;
            if (canSend is null) session.Send(call, cts.Token);
            else if (!await session.SendAsync(call, () => IsCurrent(session) && canSend(), cts.Token, progress).ConfigureAwait(false))
            {
                FailureLog.Write("agent-server.request-cancelled-before-send", correlation: call.Id, code: session.Pid,
                    level: FailureLog.Level.Info);
                return new McpReplyFrame { Id = call.Id, Error = "窗口输入已停止或代理连接已更换，未派发动作" };
            }
            return await tcs.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.agent-session-server.call-mcp-async.c4e31ede", handledRoute: true);
            return Cancelled();
        }
        catch (OperationCanceledException)
        {
            FailureLog.Write("agent-server.request-timeout", correlation: call.Id);
            drainLate = releaseLateProbe && sent;
            return new McpReplyFrame { Id = call.Id, Error = $"代理调用超时：{call.Op}", DeliveryUncertain = true };
        }
        catch (SessionRetiredException)
        {
            FailureLog.Write("agent-server.request-connection-changed", correlation: call.Id, code: session.Pid);
            return new McpReplyFrame { Id = call.Id, Ok = false, Error = "会话代理连接已变更" };
        }
        catch (Exception ex)
        {
            FailureLog.Write("agent-server.request", ex, call.Id);
            drainLate = releaseLateProbe && sent;
            return new McpReplyFrame { Id = call.Id, Ok = false, Error = $"代理请求失败（诊断编号 {call.Id}）", DeliveryUncertain = true };
        }
        finally
        {
            // An uncertain probe blocks the coordinator. Keep its one waiter until
            // the reply or session retirement, for cleanup only, never to resume capture.
            if (drainLate) _ = ReleaseLateProbeAsync(session.Generation, call.ProcessExe!, tcs.Task);
            else session.PendingMcp.TryRemove(KeyValuePair.Create(call.Id, tcs));
        }

        McpReplyFrame Cancelled()
        {
            FailureLog.Write("agent-server.request-cancelled", correlation: call.Id, level: FailureLog.Level.Info);
            return new McpReplyFrame { Id = call.Id, Ok = false, Error = "代理请求已取消", DeliveryUncertain = sent };
        }
    }

    private async Task ReleaseLateProbeAsync(string generation, string exe, Task<McpReplyFrame> pending)
    {
        try
        {
            var reply = await pending.ConfigureAwait(false);
            if (!reply.Ok || reply.WindowBinding is not { Length: 32 } binding ||
                !binding.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/')) return;
            await ReleaseWindowVideoAsync(generation, exe, binding, requireReceipt: true).ConfigureAwait(false);
        }
        catch { FailureLog.Write("agent-server.late-video-release", level: FailureLog.Level.Warning); }
    }

    public void Dispose()
    {
        AgentSession? session;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            session = _session;
            session?.Retire();
            _session = null;
        }
        try { _cts?.Cancel(); } catch (Exception ex) { FailureLog.Write("agent-server.cancel", ex, _channelId, BoundPort); }
        try { _listener?.Stop(); } catch (Exception ex) { FailureLog.Write("agent-server.stop-listener", ex, _channelId, BoundPort); }
        if (session is not null)
        {
            FailureLog.Write("agent-server.connection-closing", correlation: session.Id, code: session.Pid,
                level: FailureLog.Level.Info, observations: BoundPort);
            CompleteRequests(session);
            session.Close("服务端关闭");
        }
        try
        {
            if (_acceptTask?.Wait(TimeSpan.FromSeconds(2)) == false) FailureLog.Write("agent-server.accept-stop-timeout");
        }
        catch (Exception ex) { FailureLog.Write("agent-server.accept-stop", ex); }
        _statuses.Writer.TryComplete();
        _logs.Writer.TryComplete();
        _stats.Writer.TryComplete();
        _shots.Writer.TryComplete();
        _cts?.Dispose();
    }

    private sealed class SessionRetiredException() : IOException("会话代理连接已变更");

    private sealed class AgentSession
    {
        private long _lastMessageAt = Stopwatch.GetTimestamp();
        private int _retired;
        private volatile StatusFrame? _lastStatus;
        private volatile AckFrame? _lastAck;
        private readonly AgentFrameWriter _writer;

        public AgentSession(TcpClient tcp, AgentFrameReader reader, AgentFrameWriter writer, HelloFrame hello, string id)
        {
            Id = id;
            Tcp = tcp;
            Reader = reader;
            _writer = writer;
            Version = hello.AgentVersion;
            Implementation = hello.Impl;
            Integrity = hello.Integrity;
            Pid = hello.Pid;
            WindowsSession = hello.SessionId;
            LastCommandId = hello.LastCommandId;
            ActiveCommandId = hello.ActiveCommandId;
            LastPhase = hello.LastPhase;
            SupportsPause = hello.SupportsPause;
            WorkspaceReplayV1 = hello.WorkspaceReplayV1;
            WorkspaceCleanupV1 = hello.WorkspaceCleanupV1;
            ConditionalQueueTerminal = hello.ConditionalQueueTerminal;
            RawLogV1 = hello.RawLogV1;
        }

        public TcpClient Tcp { get; }
        public string Id { get; }
        public string Generation { get; } = Guid.NewGuid().ToString("N");
        public int WindowsSession { get; }
        public SemaphoreSlim WindowCaptureGate { get; } = new(1, 1);
        // Access under _gate. Keep at most one workspace command per connection.
        public string? ConditionalId;
        public AckFrame? ConditionalAck;
        public StatusFrame? ConditionalStatus;
        public bool WorkspaceReplayV1 { get; }
        public bool WorkspaceCleanupV1 { get; }
        public bool ConditionalQueueTerminal { get; }
        public bool RawLogV1 { get; }
        public RawLogArchivePump? RawArchive { get; set; }
        public bool SupportsMcpDesktop => string.Equals(Implementation, "rust", StringComparison.OrdinalIgnoreCase)
            && System.Version.TryParse(Version, out var version) && version >= new System.Version(3, 1, 0);
        public bool WindowCaptureNegotiated { get; set; }
        public SemaphoreSlim WindowInputGate { get; } = new(1, 1);
        public volatile bool WindowInputNegotiated;
        public bool InputV2;
        public long LastInputSequence;
        public volatile InputRelease? LastRelease;
        public volatile InputRelease? LastMove;
        public volatile InputExtensions? Extensions;
        public volatile bool V2Available;
        public volatile string? V2Binding;
        public volatile bool ActivationInFlight;
        public int WindowInputStopEpoch;
        public int WindowVideoStopEpoch;
        public AgentFrameReader Reader { get; }
        public bool? SupportsTaskStall;
        public ConcurrentDictionary<string, (TaskStallFailFrame Frame, TaskCompletionSource<string> Reply)> StallReplies { get; } = new();
        public ConcurrentDictionary<string, TaskCompletionSource<McpReplyFrame>> PendingMcp { get; } = new(StringComparer.Ordinal);
        public string Version { get; }
        public string Implementation { get; }
        public string Integrity { get; }
        public int Pid { get; }
        public string LastCommandId { get; }
        public string ActiveCommandId { get; }
        public string LastPhase { get; }
        public bool SupportsPause { get; }
        public StatusFrame? LastStatus { get => _lastStatus; set => _lastStatus = value; }

        /// <summary>
        /// 最近一条 `ack`。代理拒收（"上一轮还没跑完"）只体现在这里 ——
        /// 不记下来的话，用户看到的是"点了开始但界面一动不动"，而日志里什么都没有。
        /// </summary>
        public AckFrame? LastAck { get => _lastAck; set => _lastAck = value; }

        public bool IsRetired => Volatile.Read(ref _retired) != 0;
        public bool IsFresh => !IsRetired && Stopwatch.GetElapsedTime(Volatile.Read(ref _lastMessageAt)) <= TimeSpan.FromSeconds(20);

        public void Touch() => Volatile.Write(ref _lastMessageAt, Stopwatch.GetTimestamp());
        public void Retire() => Volatile.Write(ref _retired, 1);

        public void Send(AgentFrame frame, CancellationToken cancellation = default, Func<bool>? current = null)
        {
            _writer.Write(frame, beforeWrite: () =>
            {
                cancellation.ThrowIfCancellationRequested();
                if (IsRetired || current?.Invoke() == false) throw new SessionRetiredException();
            });
        }

        public Task<bool> SendAsync(AgentFrame frame, Func<bool> canSend, CancellationToken cancellation, AgentWriteProgress? progress = null) =>
            _writer.WriteAsync(frame, () => !IsRetired && canSend(), Abort, cancellation, progress);

        private void Abort()
        {
            Retire();
            try { Tcp.Dispose(); }
            catch (Exception error) { FailureLog.Write("agent-server.close-socket", error, Id, Pid); }
        }

        public void Close(string reason)
        {
            try { _writer.TryWrite(new ByeFrame { Reason = reason }); }
            catch (Exception error) { FailureLog.Write("agent-server.send-bye", error, Id, Pid, FailureLog.Level.Warning); }
            Abort();
        }
    }
}
