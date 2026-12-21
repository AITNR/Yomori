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
    private readonly Action<string> _log;
    private readonly Channel<StatusFrame> _statuses = Channel.CreateUnbounded<StatusFrame>();
    private readonly Channel<LogFrame> _logs = Channel.CreateUnbounded<LogFrame>();
    private readonly Channel<StatsFrame> _stats = Channel.CreateUnbounded<StatsFrame>();
    private readonly Channel<ShotFrame> _shots = Channel.CreateUnbounded<ShotFrame>();
    private readonly ConcurrentDictionary<string, AgentMasDuplexStream> _masStreams = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AgentMasAssetUpload> _masAssets = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private volatile AgentSession? _session;
    private int _boundPort;
    private int _authFailures;
    private long? _cooldownStarted;
    private bool _disposed;

    public AgentSessionServer(int port, string slug, string keyPath, Action<string> log, string? channelId = null)
    {
        _port = port;
        _boundPort = port;
        _slug = slug;
        _keyPath = keyPath;
        _channelId = channelId;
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
                RetireMasStreams(old.Generation, "会话代理连接已更换", notifyPeer: false);
                RetireMasAssets(old.Generation, "会话代理连接已更换", notifyPeer: false);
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
            string? retiredGeneration = null;
            lock (_gate)
            {
                // Replacement and shutdown own the close once they retire a session.
                closeHere = activeSession?.IsRetired != true;
                activeSession?.Retire();
                if (ReferenceEquals(_session, activeSession)) _session = null;
                if (activeSession is not null) retiredGeneration = activeSession.Generation;
            }
            if (retiredGeneration is not null)
            {
                RetireMasStreams(retiredGeneration, "会话代理连接已断开", notifyPeer: false);
                RetireMasAssets(retiredGeneration, "会话代理连接已断开", notifyPeer: false);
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
                            session.LastStatus = status;
                            routed = _statuses.Writer.TryWrite(status);
                            break;
                        case LogFrame log:
                            if (log.CaptureTail != 0) log.CaptureConnectionGeneration = session.Generation;
                            routed = _logs.Writer.TryWrite(log);
                            break;
                        case StatsFrame stats:
                            routed = _stats.Writer.TryWrite(stats);
                            break;
                        case ShotFrame shot:
                            routed = _shots.Writer.TryWrite(shot);
                            break;
                        case McpReplyFrame reply:
                            replied = session.PendingMcp.TryRemove(reply.Id, out var waiter) && waiter.TrySetResult(reply);
                            break;
                        case AckFrame ack:
                            session.LastAck = ack;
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
                case StatusFrame or LogFrame or StatsFrame or ShotFrame:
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
                case MasReadyFrame ready:
                    if (TryResolveMasStream(session, ready.ExecutionId, ready.Id, out var readyStream))
                        readyStream!.AcceptReady(ready.Pid);
                    else
                        FailureLog.Write("agent-server.mas-ready-unmatched", correlation: session.Id, code: session.Pid, level: FailureLog.Level.Warning);
                    break;
                case MasDataFrame data:
                    if (!TryResolveMasStream(session, data.ExecutionId, data.Id, out var dataStream))
                    {
                        FailureLog.Write("agent-server.mas-data-unmatched", correlation: session.Id, code: session.Pid, level: FailureLog.Level.Warning);
                        break;
                    }
                    if (!dataStream!.TryAcceptData(data, out var dataError))
                    {
                        FailureLog.Write("agent-server.mas-data-rejected", correlation: data.ExecutionId, code: session.Pid, level: FailureLog.Level.Warning);
                        Log($"拒绝 MAS 数据帧：{dataError}", session.Id);
                        break;
                    }
                    // 确认由执行流在宿主读取分片后按序发送，保证窗口真正约束内存与在途数据。
                    break;
                case MasAckFrame ack:
                    if (!TryResolveMasStream(session, ack.ExecutionId, ack.Id, out var ackStream))
                    {
                        FailureLog.Write("agent-server.mas-ack-unmatched", correlation: session.Id, code: session.Pid, level: FailureLog.Level.Warning);
                        break;
                    }
                    if (!ackStream!.TryAcceptAck(ack, out var ackError))
                    {
                        FailureLog.Write("agent-server.mas-ack-rejected", correlation: ack.ExecutionId, code: session.Pid, level: FailureLog.Level.Warning);
                        Log($"拒绝 MAS 确认帧：{ackError}", session.Id);
                    }
                    break;
                case MasDownloadAckFrame ack:
                    if (!TryResolveMasStream(session, ack.ExecutionId, ack.Id, out var downloadAckStream))
                    {
                        FailureLog.Write("agent-server.mas-download-ack-unmatched", correlation: session.Id, code: session.Pid, level: FailureLog.Level.Warning);
                        break;
                    }
                    if (!downloadAckStream!.TryAcceptDownloadAck(ack, out var downloadAckError))
                    {
                        FailureLog.Write("agent-server.mas-download-ack-rejected", correlation: ack.ExecutionId, code: session.Pid, level: FailureLog.Level.Warning);
                        Log($"拒绝下载确认帧：{downloadAckError}", session.Id);
                    }
                    break;
                case MasDownloadResultFrame result:
                    if (!TryResolveMasStream(session, result.ExecutionId, result.Id, out var downloadResultStream))
                    {
                        FailureLog.Write("agent-server.mas-download-result-unmatched", correlation: session.Id, code: session.Pid, level: FailureLog.Level.Warning);
                        break;
                    }
                    if (!downloadResultStream!.TryAcceptDownloadResult(result, out var downloadResultError))
                    {
                        FailureLog.Write("agent-server.mas-download-result-rejected", correlation: result.ExecutionId, code: session.Pid, level: FailureLog.Level.Warning);
                        Log($"拒绝下载结果帧：{downloadResultError}", session.Id);
                        break;
                    }
                    if (!result.Ok)
                    {
                        FailureLog.Write("agent-server.mas-download-failed", correlation: result.ExecutionId, code: session.Pid, level: FailureLog.Level.Warning);
                        Log($"目标代理下载结果传输失败：{result.Error}", session.Id);
                    }
                    break;
                case MasComponentAckFrame ack:
                    if (!TryResolveMasAsset(session, ack.ExecutionId, ack.Id, ack.Name, out var ackUpload))
                    {
                        FailureLog.Write("agent-server.mas-component-ack-unmatched", correlation: session.Id, code: session.Pid, level: FailureLog.Level.Warning);
                        break;
                    }
                    if (!ackUpload!.TryAcceptAck(ack, out var componentAckError))
                    {
                        FailureLog.Write("agent-server.mas-component-ack-rejected", correlation: ack.ExecutionId, code: session.Pid, level: FailureLog.Level.Warning);
                        Log($"拒绝组件确认帧：{componentAckError}", session.Id);
                    }
                    break;
                case MasComponentResultFrame result:
                    if (!TryResolveMasAsset(session, result.ExecutionId, result.Id, result.Name, out var resultUpload))
                    {
                        FailureLog.Write("agent-server.mas-component-result-unmatched", correlation: session.Id, code: session.Pid, level: FailureLog.Level.Warning);
                        break;
                    }
                    if (!resultUpload!.TryAcceptResult(result, out var componentResultError))
                    {
                        FailureLog.Write("agent-server.mas-component-result-rejected", correlation: result.ExecutionId, code: session.Pid, level: FailureLog.Level.Warning);
                        Log($"拒绝组件结果帧：{componentResultError}", session.Id);
                        break;
                    }
                    _masAssets.TryRemove(KeyValuePair.Create(resultUpload.Key, resultUpload));
                    if (!result.Ok)
                    {
                        FailureLog.Write("agent-server.mas-component-failed", correlation: result.ExecutionId, code: session.Pid, level: FailureLog.Level.Warning);
                        Log($"目标代理组件同步失败：{result.Error}", session.Id);
                    }
                    break;
                case MasClosedFrame closed:
                    if (TryResolveMasStream(session, closed.ExecutionId, closed.Id, out var closedStream))
                    {
                        _masStreams.TryRemove(KeyValuePair.Create(closed.ExecutionId, closedStream!));
                        closedStream!.OnPeerClosed(closed.Reason);
                    }
                    else
                    {
                        FailureLog.Write("agent-server.mas-closed-unmatched", correlation: session.Id, code: session.Pid, level: FailureLog.Level.Info);
                    }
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
        try { session.Send(command); }
        catch (Exception ex)
        {
            Trace("master_write_failed", command.Id, 0, ex.HResult, Elapsed(started));
            FailureLog.Write("agent-server.send-command", ex, command.Id);
            throw;
        }
        Trace("master_sent", command.Id, 0, session.Pid, Elapsed(started));
        return true;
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
        foreach (var (id, _) in session.PendingMcp)
        {
            if (!session.PendingMcp.TryRemove(id, out var waiter)) continue;
            FailureLog.Write("agent-server.request-disconnected", correlation: id, code: session.Pid);
            waiter.TrySetResult(new McpReplyFrame { Id = id, Ok = false, Error = "会话代理连接已断开" });
        }
    }

    public bool SendStop(string id, bool emergency)
    {
        var session = _session;
        if (session is null || !session.IsFresh)
        {
            FailureLog.Write("agent-server.stop-offline", correlation: id);
            return false;
        }
        return SendStopTo(session, id, emergency);
    }

    internal bool SendConditionalStop(string generation, string id)
    {
        var session = _session;
        if (session is not { IsFresh: true, ConditionalQueueTerminal: true, Implementation: "rust" }) return false;
        // A reconnect may stop the original command only if the authenticated
        // Rust agent claims it in Hello. This is not evidence of cancellation.
        if (session.Generation != generation && session.ActiveCommandId != id) return false;
        return SendStopTo(session, id, emergency: true);
    }

    private bool SendStopTo(AgentSession session, string id, bool emergency)
    {
        try { session.Send(new StopFrame { Id = id, Emergency = emergency }); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            FailureLog.Write("agent-server.send-stop", ex, id);
            return false;
        }
        Trace("master_stop", id, 0, emergency ? 1 : 0, 0);
        return true;
    }

    public bool SupportsPause => _session is { IsFresh: true, SupportsPause: true };

    public bool SendPause(string id, bool paused)
    {
        var session = _session;
        if (session is not { IsFresh: true, SupportsPause: true })
        {
            FailureLog.Write("agent-server.pause-unavailable", correlation: id);
            return false;
        }
        try { session.Send(new SetPausedFrame { Id = id, Paused = paused }); }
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

    public bool SendRelativeMouse(int dx, int dy, int downMask = 0, int upMask = 0, int wheel = 0, bool releaseAll = false)
    {
        if (_session is not { IsFresh: true } session ||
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

    internal bool SupportsConditionalTerminal => _session is { IsFresh: true, ConditionalQueueTerminal: true };

    internal AckFrame? ReadConditionalAck(string generation, string id)
    {
        var session = _session;
        if (session is not { IsFresh: true, ConditionalQueueTerminal: true } || session.Generation != generation)
            return null;
        return session.LastAck is { } ack && ack.Id == id ? ack : null;
    }

    internal string? CurrentGeneration => _session is { IsFresh: true } session ? session.Generation : null;

    internal const int MinimumMasExecutor = 1;
    internal const int MinimumMasExecutorInheritAdmin = 4;
    internal const int MinimumRemoteMasExecutor = MasRemoteTransport.MinimumRemoteMasExecutor;

    internal int CurrentMasAgent(string generation) =>
        _session is { IsFresh: true, WindowsSession: > 0, Implementation: "rust" } s &&
        s.Generation == generation && s.MasExecutor >= MinimumMasExecutor ? s.Pid : 0;

    internal int CurrentRemoteMasAgent(string generation) =>
        _session is { IsFresh: true, WindowsSession: > 0, Implementation: "rust" } s &&
        s.Generation == generation && s.MasExecutor >= MinimumRemoteMasExecutor &&
        MasRemoteTransport.IsAccountSid(s.AccountSid) ? s.Pid : 0;

    internal string? CurrentMasAccountSid(string generation) =>
        _session is { IsFresh: true, WindowsSession: > 0, Implementation: "rust" } s &&
        s.Generation == generation && s.MasExecutor >= MinimumRemoteMasExecutor &&
        MasRemoteTransport.IsAccountSid(s.AccountSid) ? s.AccountSid : null;

    internal string DescribeMasInheritAdminRejection(string? generation)
    {
        var session = _session;
        if (session is null || !session.IsFresh || generation is null || session.Generation != generation)
            return "代理会话未连接或连接代次已变化，请重新连接后再试。";
        if (!string.Equals(session.Implementation, "rust", StringComparison.OrdinalIgnoreCase) ||
            session.MasExecutor < MinimumMasExecutorInheritAdmin)
            return "该 MAS 插件需要沿用管理员权限，当前通道代理版本过旧；请更新并重连代理后重试。";
        return string.Empty;
    }

    internal string DescribeRemoteMasRejection(string? generation, bool requireInheritAdmin = false)
    {
        var session = _session;
        if (session is null || !session.IsFresh || generation is null || session.Generation != generation)
            return "代理会话未连接或连接代次已变化，请重连后再试。";
        if (!string.Equals(session.Implementation, "rust", StringComparison.OrdinalIgnoreCase))
            return "跨电脑 MAS 执行需要新版 Rust 代理。";
        if (session.MasExecutor < MinimumRemoteMasExecutor)
            return "目标代理版本过旧，不支持跨电脑 MAS 执行；请更新并重新部署代理后重连。";
        if (requireInheritAdmin && session.MasExecutor < MinimumMasExecutorInheritAdmin)
            return "该 MAS 插件需要沿用管理员权限，目标代理版本过旧；请更新并重连代理后重试。";
        if (session.WindowsSession <= 0)
            return "目标代理未上报有效的 Windows 会话。";
        if (!MasRemoteTransport.IsAccountSid(session.AccountSid))
            return "目标代理未上报有效的账户 SID，无法绑定执行账户。";
        return string.Empty;
    }

    internal AgentMasDuplexStream CreateRemoteMasStream(string generation, string commandId, string executionId,
        string accountSid, bool requireInheritAdmin = false)
    {
        var session = _session;
        var rejection = DescribeRemoteMasRejection(generation, requireInheritAdmin);
        if (rejection.Length > 0) throw new InvalidOperationException(rejection);
        if (session is null || !string.Equals(session.AccountSid, accountSid, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("目标代理账户与请求账户不一致。");
        if (!MasRemoteTransport.IsExecutionId(executionId))
            throw new InvalidOperationException("MAS 执行标识无效。");
        AgentMasDuplexStream? stream = null;
        stream = new AgentMasDuplexStream(generation, commandId, executionId, accountSid,
            (frame, cancellation) => SendMasAsync(generation, frame, cancellation),
            self => _masStreams.TryRemove(KeyValuePair.Create(executionId, self)),
            session.MasExecutor);
        if (!_masStreams.TryAdd(executionId, stream))
            throw new InvalidOperationException("MAS 执行标识重复。");
        return stream;
    }

    internal Task<int> WaitRemoteMasReadyAsync(AgentMasDuplexStream stream, CancellationToken cancellationToken)
    {
        if (!IsStreamCurrent(stream)) throw new InvalidOperationException("MAS 远端执行流已失效。");
        return stream.WaitReadyAsync(cancellationToken);
    }

    internal void CancelRemoteMas(string commandId, string reason)
    {
        foreach (var stream in _masStreams.Values)
        {
            if (!string.Equals(stream.CommandId, commandId, StringComparison.Ordinal)) continue;
            if (!_masStreams.TryRemove(KeyValuePair.Create(stream.ExecutionId, stream))) continue;
            stream.CancelFromServer(reason, notifyPeer: true);
        }
    }

    private bool IsStreamCurrent(AgentMasDuplexStream stream)
    {
        var session = _session;
        return session is { IsFresh: true } && session.Generation == stream.Generation &&
            string.Equals(session.AccountSid, stream.AccountSid, StringComparison.OrdinalIgnoreCase);
    }

    private bool TryResolveMasStream(AgentSession session, string executionId, string commandId, out AgentMasDuplexStream? stream)
    {
        stream = null;
        if (!IsCurrent(session) || !MasRemoteTransport.IsExecutionId(executionId)) return false;
        if (!_masStreams.TryGetValue(executionId, out var candidate)) return false;
        if (candidate.Generation != session.Generation ||
            !string.Equals(candidate.CommandId, commandId, StringComparison.Ordinal) ||
            !string.Equals(candidate.AccountSid, session.AccountSid, StringComparison.OrdinalIgnoreCase))
            return false;
        stream = candidate;
        return true;
    }

    private Task<bool> SendMasAsync(string generation, AgentFrame frame, CancellationToken cancellationToken)
    {
        var session = _session;
        if (session is null || session.Generation != generation) return Task.FromResult(false);
        return session.SendAsync(frame, () => IsCurrent(session) && session.Generation == generation, cancellationToken);
    }

    internal AgentMasAssetUpload CreateMasAssetUpload(string generation, string commandId, string executionId,
        string accountSid, string name, string hash, long bytes, bool requireInheritAdmin = false)
    {
        var session = _session;
        var rejection = DescribeRemoteMasRejection(generation, requireInheritAdmin);
        if (rejection.Length > 0) throw new InvalidOperationException(rejection);
        if (session is null || !string.Equals(session.AccountSid, accountSid, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("目标代理账户与请求账户不一致。");
        AgentMasAssetUpload? upload = null;
        upload = new AgentMasAssetUpload(generation, commandId, executionId, accountSid, name, hash, bytes,
            (frame, cancellation) => SendMasAsync(generation, frame, cancellation),
            self => _masAssets.TryRemove(KeyValuePair.Create(self.Key, self)));
        if (!_masAssets.TryAdd(upload.Key, upload))
            throw new InvalidOperationException("同一执行和组件的同步正在进行。");
        return upload;
    }

    internal void SendMasAssetBegin(AgentMasAssetUpload upload, CancellationToken cancellationToken)
    {
        var session = _session;
        if (session is null || session.Generation != upload.Generation || !_masAssets.ContainsKey(upload.Key))
            throw new InvalidOperationException("组件同步会话已变更，无法开始传输。");
        upload.SendBeginAsync(cancellationToken).GetAwaiter().GetResult();
    }

    private bool TryResolveMasAsset(AgentSession session, string executionId, string commandId, string name,
        out AgentMasAssetUpload? upload)
    {
        upload = null;
        if (!IsCurrent(session) || !MasRemoteTransport.IsExecutionId(executionId)) return false;
        if (!_masAssets.TryGetValue(executionId + "/" + name, out var candidate)) return false;
        if (candidate.Generation != session.Generation ||
            !string.Equals(candidate.CommandId, commandId, StringComparison.Ordinal) ||
            !string.Equals(candidate.AccountSid, session.AccountSid, StringComparison.OrdinalIgnoreCase))
            return false;
        upload = candidate;
        return true;
    }

    private void RetireMasAssets(string generation, string reason, bool notifyPeer)
    {
        foreach (var upload in _masAssets.Values)
        {
            if (upload.Generation != generation) continue;
            if (!_masAssets.TryRemove(KeyValuePair.Create(upload.Key, upload))) continue;
            upload.CancelFromServer(reason, notifyPeer);
        }
    }

    private void RetireAllMasAssets(string reason)
    {
        foreach (var key in _masAssets.Keys.ToArray())
        {
            if (!_masAssets.TryRemove(key, out var upload)) continue;
            upload.CancelFromServer(reason, notifyPeer: false);
        }
    }

    private void RetireMasStreams(string generation, string reason, bool notifyPeer)
    {
        foreach (var stream in _masStreams.Values)
        {
            if (stream.Generation != generation) continue;
            if (!_masStreams.TryRemove(KeyValuePair.Create(stream.ExecutionId, stream))) continue;
            stream.CancelFromServer(reason, notifyPeer);
        }
    }

    private void RetireAllMasStreams(string reason)
    {
        foreach (var executionId in _masStreams.Keys.ToArray())
        {
            if (!_masStreams.TryRemove(executionId, out var stream)) continue;
            stream.CancelFromServer(reason, notifyPeer: false);
        }
    }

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
        CancellationToken cancellation, Func<bool>? canSend = null) =>
        _session is { IsFresh: true } session && session.Generation == generation
            ? CallMcpAsync(session, call, timeout, cancellation, canSend)
            : Task.FromResult(new McpReplyFrame { Id = call.Id, Error = "会话代理连接已变更" });

    internal bool MatchesWindowSession(uint id) => _session is { IsFresh: true } s && s.WindowsSession == id;
    internal bool IndependentInput(string generation, string? binding) => binding != null &&
        _session is { IsFresh: true } s && s.Generation == generation && s.V2Binding == binding;

    internal int? CaptureEpoch(string generation) =>
        _session is { IsFresh: true } session && session.Generation == generation
            ? Volatile.Read(ref session.WindowInputStopEpoch) : null;

    internal void RevokeCaptures()
    {
        if (_session is { } session) Interlocked.Increment(ref session.WindowInputStopEpoch);
    }

    // gpu_info is the capability probe and size negotiation. Never retry via an
    // older screenshot opcode, even when the peer does not recognize this one.
    internal async Task<(McpReplyFrame Reply, string Generation, int Epoch)> CaptureGpuAsync(
        McpCallFrame call, string? expectedGeneration, CancellationToken cancellation, int? expectedEpoch = null,
        FrameTimings? timings = null, Action<McpReplyFrame>? validateReply = null)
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
                reply = await CallMcpAsync(session, call, TimeSpan.FromSeconds(4), cancellation, Valid).ConfigureAwait(false);
            var rpcUs = call.Diagnostics ? Stopwatch.GetElapsedTime(rpcStart).Ticks / 10 : 0;
            timings?.Agent(reply.FrameTimingUs, confirm);
            if (!Valid()) throw Reject(IsCurrent(session) ? "agent-server.gpu-reply-revoked" : "agent-server.gpu-reply-replaced",
                "取帧已取消或代理已换代");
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
            if (confirm) session.V2Binding = call.Op == "gpu_v2_confirm" ? reply.WindowBinding : null;
            if (call.Op == "gpu_v2_info") session.V2Available = true;
            return (reply, session.Generation, epoch);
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

    internal async Task<McpReplyFrame> WindowInputAsync(string generation, McpCallFrame call, CancellationToken cancellation,
        Func<bool>? dispatchAllowed = null)
    {
        if (string.IsNullOrEmpty(call.Id)) call.Id = Guid.NewGuid().ToString("N")[..12];
        if (_session is not { IsFresh: true } session || session.Generation != generation)
            return Reject("agent-server.window-input-generation-changed", "代理连接代次已改变；请重新观察");
        var stop = call.Op == "window_input_stop";
        if (stop)
        {
            Interlocked.Increment(ref session.WindowInputStopEpoch);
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
            var missingLease = call.WindowInput?.Action == "acquire" && reply.Ok && string.IsNullOrWhiteSpace(reply.Data);
            var release = action == "click" && reply.Ok ? ValidateClick(call, reply.Data, epoch) : null;
            var missingClick = action == "click" && reply.Ok && (release == null || release.Sequence <= session.LastInputSequence);
            if (release != null && !missingClick && StillCurrent())
            {
                session.LastInputSequence = release.Sequence;
                session.LastRelease = release;
                session.LastMove = null;
            }
            if (reply.Ok && action is "close" or "acquire") session.LastMove = session.LastRelease = null;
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
        CancellationToken cancellation, Func<bool>? canSend = null)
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
            else if (!await session.SendAsync(call, () => IsCurrent(session) && canSend(), cts.Token).ConfigureAwait(false))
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
            return new McpReplyFrame { Id = call.Id, Ok = false, Error = $"代理请求失败（诊断编号 {call.Id}）", DeliveryUncertain = true };
        }
        finally { session.PendingMcp.TryRemove(KeyValuePair.Create(call.Id, tcs)); }

        McpReplyFrame Cancelled()
        {
            FailureLog.Write("agent-server.request-cancelled", correlation: call.Id, level: FailureLog.Level.Info);
            return new McpReplyFrame { Id = call.Id, Ok = false, Error = "代理请求已取消", DeliveryUncertain = sent };
        }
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
        RetireAllMasStreams("服务端关闭");
        RetireAllMasAssets("服务端关闭");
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
            ConditionalQueueTerminal = hello.ConditionalQueueTerminal;
            MasExecutor = hello.MasExecutor;
            AccountSid = hello.AccountSid;
        }

        public TcpClient Tcp { get; }
        public string Id { get; }
        public string Generation { get; } = Guid.NewGuid().ToString("N");
        public int WindowsSession { get; }
        public SemaphoreSlim WindowCaptureGate { get; } = new(1, 1);
        public bool ConditionalQueueTerminal { get; }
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
        public AgentFrameReader Reader { get; }
        public ConcurrentDictionary<string, TaskCompletionSource<McpReplyFrame>> PendingMcp { get; } = new(StringComparer.Ordinal);
        public string Version { get; }
        public string Implementation { get; }
        public string Integrity { get; }
        public int Pid { get; }
        public string LastCommandId { get; }
        public string ActiveCommandId { get; }
        public string LastPhase { get; }
        public bool SupportsPause { get; }
        public int MasExecutor { get; }
        public string AccountSid { get; }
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

        public void Send(AgentFrame frame, CancellationToken cancellation = default)
        {
            _writer.Write(frame, beforeWrite: () =>
            {
                cancellation.ThrowIfCancellationRequested();
                if (IsRetired) throw new SessionRetiredException();
            });
        }

        public Task<bool> SendAsync(AgentFrame frame, Func<bool> canSend, CancellationToken cancellation) =>
            _writer.WriteAsync(frame, () => !IsRetired && canSend(), Abort, cancellation);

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
