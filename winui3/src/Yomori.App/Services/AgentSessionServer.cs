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
using System.Threading.Channels;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class AgentSessionServer : IDisposable
{
    private const int HandshakeTimeoutMs = 5000;

    private readonly int _port;
    private readonly string _slug;
    private readonly string _keyPath;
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
    private int _authFailures;
    private DateTime _cooldownUntil = DateTime.MinValue;

    public AgentSessionServer(int port, string slug, string keyPath, Action<string> log)
    {
        _port = port;
        _slug = slug;
        _keyPath = keyPath;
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

    public void Start()
    {
        _cts = new CancellationTokenSource();
        try
        {
            _listener = new TcpListener(IPAddress.Loopback, _port);
            _listener.Start();
        }
        catch (SocketException ex)
        {
            throw new InvalidOperationException(
                $"代理监听端口 {_port}（账户 {_slug}）无法绑定：{ex.SocketErrorCode}。请在通道设置里改端口。", ex);
        }

        _acceptTask = Task.Factory.StartNew(
            () => AcceptLoopAsync(_cts!.Token).GetAwaiter().GetResult(),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient? tcp = null;
            try
            {
                tcp = await _listener!.AcceptTcpClientAsync(token).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(tcp, token));
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _log($"接受代理连接失败：{ex.GetType().Name}: {ex.Message}");
                tcp?.Dispose();
            }
        }
    }

    private async Task HandleClientAsync(TcpClient tcp, CancellationToken token)
    {
        AgentSession? attached = null;
        try
        {
            // Bound synchronous legacy writes too, including a best-effort bye when replacing a connection.
            tcp.SendTimeout = 3000;
            var key = AgentKeyStore.ReadKey(_keyPath);
            if (key is null)
            {
                _log($"拒绝代理连接：未配置 {_slug} 的 agent.key。");
                tcp.Dispose();
                return;
            }

            if (DateTime.Now < _cooldownUntil)
            {
                _log($"代理认证冷却中，拒绝 {_slug} 的连接。");
                tcp.Dispose();
                return;
            }

            using var timeout = new CancellationTokenSource(HandshakeTimeoutMs);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);

            var stream = tcp.GetStream();
            var reader = new AgentFrameReader(stream);
            var writer = new AgentFrameWriter(stream);

            var nonce = RandomNumberGenerator.GetBytes(32);
            writer.Write(new ChallengeFrame { Nonce = Convert.ToBase64String(nonce) });

            var auth = await Task.Run(() => reader.ReadFrame(), linked.Token).ConfigureAwait(false);
            if (auth is not AuthFrame authFrame)
            {
                await RejectAsync(writer, "握手首帧不是 auth").ConfigureAwait(false);
                return;
            }

            var expected = AgentKeyStore.ComputeMac(
                key, nonce, Convert.FromBase64String(authFrame.AgentNonce));
            var actual = Convert.FromBase64String(authFrame.Mac);
            if (!AgentKeyStore.FixedTimeEquals(expected, actual))
            {
                // 单次失败也要留痕：连续三次才写冷却日志会让运维在排查「代理连不上」时
                // 完全看不到真正的拒绝原因。只写原因，不写 nonce / MAC / 密码。
                _log($"拒绝代理连接：{_slug} 认证失败。");
                RegisterAuthFailure();
                // 代理按协议在 auth 后紧接着发 hello。若不先把在途的 hello 读干净，
                // 带未读入站数据关闭 socket 会发 RST，客户端还没读到 hello_reject
                // 就先收到 connection reset，拒绝原因彻底丢失。
                await DrainPendingFrameAsync(reader, linked.Token).ConfigureAwait(false);
                await RejectAsync(writer, "认证失败").ConfigureAwait(false);
                return;
            }

            var hello = await Task.Run(() => reader.ReadFrame(), linked.Token).ConfigureAwait(false);
            if (hello is not HelloFrame helloFrame)
            {
                await RejectAsync(writer, "握手第二帧不是 hello").ConfigureAwait(false);
                return;
            }

            if (!string.Equals(helloFrame.User, _slug, StringComparison.OrdinalIgnoreCase))
            {
                _log($"拒绝代理连接：{_slug} 账户不匹配，收到 {helloFrame.User}。");
                RegisterAuthFailure();
                await RejectAsync(writer, $"账户不匹配：期望 {_slug}，收到 {helloFrame.User}").ConfigureAwait(false);
                return;
            }

            _authFailures = 0;
            var session = new AgentSession(tcp, stream, writer, helloFrame);
            writer.Write(new HelloOkFrame
            {
                ServerVersion = "3.0.0",
                HeartbeatSeconds = 10,
            });
            AgentSession? old;
            lock (_gate)
            {
                old = _session;
                _session = attached = session;
            }
            old?.Close("被新连接替换");

            _log($"代理已连接：{_slug} · {helloFrame.AgentVersion} · {helloFrame.Impl} · {helloFrame.Integrity}。");

            await ReadLoopAsync(session, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log($"代理会话异常：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            lock (_gate)
            {
                if (_session?.Tcp == tcp) _session = null;
            }
            attached?.FailPendingMcp();
            tcp.Dispose();
        }
    }

    private async Task ReadLoopAsync(AgentSession session, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var frame = await Task.Run(() => session.Reader.ReadFrame(), token).ConfigureAwait(false);
            if (frame is null) return;

            session.Touch();
            switch (frame)
            {
                case StatusFrame status:
                    session.LastStatus = status;
                    session.RecordTerminal(status.Id, status.Phase);
                    await _statuses.Writer.WriteAsync(status, token).ConfigureAwait(false);
                    break;
                case LogFrame log:
                    await _logs.Writer.WriteAsync(log, token).ConfigureAwait(false);
                    break;
                case StatsFrame stats:
                    await _stats.Writer.WriteAsync(stats, token).ConfigureAwait(false);
                    break;
                case ShotFrame shot:
                    await _shots.Writer.WriteAsync(shot, token).ConfigureAwait(false);
                    break;
                case McpReplyFrame mcpReply:
                    if (session.PendingMcp.TryRemove(mcpReply.Id, out var waiter))
                    {
                        waiter.TrySetResult(mcpReply);
                    }
                    break;
                case PingFrame ping:
                    if (string.Equals(ping.Type, AgentMessageTypes.Ping, StringComparison.Ordinal))
                    {
                        session.Send(new PingFrame { Type = AgentMessageTypes.Pong, T = ping.T });
                    }
                    break;
                case AckFrame ack:
                    Trace("master_ack", ack.Id, 0, ack.Ok ? 1 : 0, 0);
                    if (_session is not null)
                    {
                        _session.LastAck = ack;
                    }

                    if (!ack.Ok)
                    {
                        // 拒收必须留痕：否则"点了开始但没反应"在两端日志里都查不到原因。
                        _log($"代理拒收了指令 {ack.Id}（上一轮还没跑完）。");
                    }

                    break;
                default:
                    _log($"忽略来自代理的消息：{frame.Type}");
                    break;
            }
        }
    }

    private void RegisterAuthFailure()
    {
        _authFailures++;
        if (_authFailures >= 3)
        {
            _cooldownUntil = DateTime.Now.AddSeconds(30);
            _authFailures = 0;
            _log($"{_slug} 代理认证连续失败 3 次，冷却 30 秒。");
        }
    }

    /// <summary>读完在途帧再拒绝，避免关闭 socket 时因未读入站数据发 RST。</summary>
    private static async Task DrainPendingFrameAsync(AgentFrameReader reader, CancellationToken token)
    {
        try
        {
            _ = await Task.Run(() => reader.ReadFrame(), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* 客户端不按协议补发 hello 时也不耽误拒绝 */ }
    }

    private static async Task RejectAsync(AgentFrameWriter writer, string reason)
    {
        writer.Write(new HelloRejectFrame { Reason = reason });
        await Task.CompletedTask.ConfigureAwait(false);
    }

    public bool SendCommand(CommandFrame command) => SendCommand(command, out _);

    public bool SendCommand(CommandFrame command, out string error)
    {
        error = string.Empty;
        var started = Stopwatch.GetTimestamp();
        var session = _session;
        Trace("master_send", command.Id, 0, session?.Pid ?? 0, 0);
        if (session is null || !session.IsFresh)
        {
            error = $"{_slug} 的代理未连接。";
            _log($"无法下发指令：{error}");
            Trace("master_blocked", command.Id, 0, 1, Elapsed(started));
            return false;
        }
        if (command.Tasks.Exists(task => task.HasEnabledSubtasks)
            && (!string.Equals(session.Implementation, "rust", StringComparison.OrdinalIgnoreCase)
                || !Version.TryParse(session.Version, out var version) || version < new Version(3, 0, 4)))
        {
            error = "目标通道的代理不支持子任务。请部署 Rust 代理 3.0.4 或更高版本后重连。";
            Trace("master_blocked", command.Id, 0, 2, Elapsed(started));
            return false;
        }
        try { session.Send(command); }
        catch (Exception ex)
        {
            Trace("master_write_failed", command.Id, 0, ex.HResult, Elapsed(started));
            throw;
        }
        Trace("master_sent", command.Id, 0, session.Pid, Elapsed(started));
        return true;
    }

    private static long Elapsed(long started) => (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;

    private void Trace(string stage, string id, int task, long value, long elapsed)
    {
        if (id.Length != 12 || !id.All(Uri.IsHexDigit)) return;
        try { _log(FormattableString.Invariant($"[{DateTimeOffset.UtcNow:O}] [diag-v1] {stage} {id} {task} {value} {elapsed} {Environment.ProcessId}")); }
        catch { /* Diagnostics must not alter the command lifecycle. */ }
    }

    public bool SendStop(string id, bool emergency)
    {
        var session = _session;
        if (session is null || !session.IsFresh) return false;
        try { session.Send(new StopFrame { Id = id, Emergency = emergency }); }
        catch (IOException) { return false; }
        catch (ObjectDisposedException) { return false; }
        Trace("master_stop", id, 0, emergency ? 1 : 0, 0);
        return true;
    }

    public bool SupportsPause => _session is { IsFresh: true, SupportsPause: true };

    public bool SendPause(string id, bool paused)
    {
        var session = _session;
        if (session is not { IsFresh: true, SupportsPause: true }) return false;
        try { session.Send(new SetPausedFrame { Id = id, Paused = paused }); }
        catch (IOException) { return false; }
        catch (ObjectDisposedException) { return false; }
        return true;
    }

    internal void SendLogErrorCapture(string id, string task, string captureId, ulong tailToken)
    {
        if (_session is not { IsFresh: true } session || tailToken == 0 || session.Implementation != "rust" ||
            !AgentVersionInfo.IsAtLeast(session.Version, "3.2.4")) return;
        try { session.Send(new CaptureLogErrorFrame { Id = id, TaskName = task, CaptureId = captureId, TailToken = tailToken }); }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    private const string WindowCaptureCapability = "window_capture_v1";
    public bool SupportsMcpDesktop => _session is { IsFresh: true, SupportsMcpDesktop: true };

    public Task<McpReplyFrame> CallMcpAsync(McpCallFrame call, TimeSpan timeout, CancellationToken cancellation) =>
        _session is { IsFresh: true } session
            ? CallMcpAsync(session, call, timeout, cancellation)
            : Task.FromResult(new McpReplyFrame { Id = call.Id, Ok = false, Error = $"{_slug} 会话代理未连接" });

    internal async Task<(McpReplyFrame Reply, string? Generation)> CaptureWindowAsync(string processExe, CancellationToken cancellation)
    {
        if (_session is not { IsFresh: true } session)
            return (new McpReplyFrame { Error = $"{_slug} 会话代理未连接" }, null);
        if (!session.SupportsMcpDesktop)
            return (new McpReplyFrame { Error = "当前代理不支持窗口取帧，请部署新版 Rust 代理" }, null);
        if (!await session.WindowCaptureGate.WaitAsync(0, cancellation).ConfigureAwait(false))
            return (new McpReplyFrame { Error = "此通道正在采集窗口，请等待当前请求结束" }, null);
        try
        {
            if (!session.WindowCaptureNegotiated)
            {
                var capability = await CallMcpAsync(session, new McpCallFrame { Op = "window_capabilities" }, TimeSpan.FromSeconds(5), cancellation).ConfigureAwait(false);
                if (!IsCurrent(session)) return (Replaced(), null);
                if (!capability.Ok || capability.Data != WindowCaptureCapability)
                    return (new McpReplyFrame { Error = $"未协商到窗口取帧能力（{capability.Error}），请检查连接或部署新版 Rust 代理" }, null);
                session.WindowCaptureNegotiated = true;
            }
            var reply = await CallMcpAsync(session, new McpCallFrame { Op = "observe_window", ProcessExe = processExe }, TimeSpan.FromSeconds(5), cancellation).ConfigureAwait(false);
            return IsCurrent(session) ? (reply, session.Generation) : (Replaced(), null);
        }
        finally { session.WindowCaptureGate.Release(); }

        static McpReplyFrame Replaced() => new() { Error = "窗口取帧期间代理连接已更换或已断开" };
    }

    internal string? CurrentGeneration => _session is { IsFresh: true } session ? session.Generation : null;

    internal bool IsCurrentGeneration(string? generation) =>
        generation is not null && _session is { IsFresh: true } session && session.Generation == generation;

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
        FrameTimings? timings = null)
    {
        if (_session is not { IsFresh: true, SupportsMcpDesktop: true } session ||
            (expectedGeneration is not null && session.Generation != expectedGeneration))
            throw new InvalidOperationException("显存取帧连接不可用或已换代");
        var epoch = Volatile.Read(ref session.WindowInputStopEpoch);
        if (expectedEpoch.HasValue && expectedEpoch != epoch) throw new InvalidOperationException("取帧已停止");
        using (new FrameTimings.Span(timings, FrameTimings.Stage.CaptureGate))
        {
            if (!await session.WindowCaptureGate.WaitAsync(1500, cancellation).ConfigureAwait(false))
                throw new InvalidOperationException("此通道正在取帧");
        }
        try
        {
            call.FrameTiming = timings != null;
            var confirm = call.Op is "gpu_confirm" or "gpu_v2_confirm";
            bool Valid() => epoch == Volatile.Read(ref session.WindowInputStopEpoch) && IsCurrent(session);
            McpReplyFrame reply;
            using (new FrameTimings.Span(timings, confirm ? FrameTimings.Stage.ConfirmRpc : FrameTimings.Stage.CaptureRpc))
                reply = await CallMcpAsync(session, call, TimeSpan.FromSeconds(4), cancellation, Valid).ConfigureAwait(false);
            timings?.Agent(reply.FrameTimingUs, confirm);
            if (!Valid()) throw new InvalidOperationException("取帧已取消或代理已换代");
            if (!reply.Ok) throw new InvalidOperationException($"显存取帧失败，请核对代理版本和窗口：{reply.Error}");
            if (confirm) session.V2Binding = call.Op == "gpu_v2_confirm" ? reply.WindowBinding : null;
            if (call.Op == "gpu_v2_info") session.V2Available = true;
            return (reply, session.Generation, epoch);
        }
        finally { session.WindowCaptureGate.Release(); }
    }

    internal async Task<McpReplyFrame> WindowInputAsync(string generation, McpCallFrame call, CancellationToken cancellation)
    {
        if (_session is not { IsFresh: true } session || session.Generation != generation)
            return new McpReplyFrame { Error = "代理连接代次已改变；请重新观察" };
        var stop = call.Op == "window_input_stop";
        if (stop)
        {
            Interlocked.Increment(ref session.WindowInputStopEpoch);
            if (!session.WindowInputNegotiated && !session.ActivationInFlight && !session.V2Available)
                return new McpReplyFrame { Error = "此连接尚未协商窗口输入能力；尚未派发的窗口输入已取消" };
            var reply = await CallMcpAsync(session, call, TimeSpan.FromSeconds(3), cancellation, () => true).ConfigureAwait(false);
            return IsCurrent(session) ? reply : new McpReplyFrame { Error = "代理连接已换代；原租约释放未确认",
                DeliveryUncertain = true, CleanupConfirmed = false };
        }

        var epoch = Volatile.Read(ref session.WindowInputStopEpoch);
        if (!await session.WindowInputGate.WaitAsync(0, cancellation).ConfigureAwait(false))
            return new McpReplyFrame { Error = "上一项窗口输入请求尚未结束；不要并发派发" };
        try
        {
            bool StillCurrent() => epoch == Volatile.Read(ref session.WindowInputStopEpoch);
            if (!session.WindowInputNegotiated)
            {
                var capability = await CallMcpAsync(session, new McpCallFrame { Op = "window_input_capabilities" },
                    TimeSpan.FromSeconds(3), cancellation, StillCurrent).ConfigureAwait(false);
                if (!IsCurrent(session) || !StillCurrent())
                    return new McpReplyFrame { Error = "代理连接已更换或窗口输入已停止，未派发动作" };
                if (capability.DeliveryUncertain)
                    return new McpReplyFrame { Error = $"窗口输入能力探测未完成，未派发动作：{capability.Error}" };
                if (!capability.Ok || capability.Data != "window_input_v1")
                    return new McpReplyFrame { Error = "当前代理不支持窗口输入，请检查连接或部署新版代理" };
                session.WindowInputNegotiated = true;
            }
            var reply = await CallMcpAsync(session, call, TimeSpan.FromSeconds(3), cancellation, StillCurrent).ConfigureAwait(false);
            if (!IsCurrent(session)) return new McpReplyFrame { Error = "代理连接已换代；原租约释放未确认", DeliveryUncertain = true, CleanupConfirmed = false };
            var missingLease = call.WindowInput?.Action == "acquire" && reply.Ok && string.IsNullOrWhiteSpace(reply.Data);
            if (!reply.DeliveryUncertain && !missingLease)
                return StillCurrent() || !reply.Ok ? reply : new McpReplyFrame { Error = "动作与停止并发；请确认停止回执并重新观察",
                    DeliveryUncertain = true };

            // Never replay a down whose reply may have been lost. Cleanup uses only this connection.
            var cleanup = await CallMcpAsync(session, new McpCallFrame { Op = "window_input_stop" },
                TimeSpan.FromSeconds(2), CancellationToken.None, () => true).ConfigureAwait(false);
            var confirmed = cleanup.Ok && IsCurrent(session);
            var error = missingLease ? "代理未返回 lease_id" : reply.Error;
            return new McpReplyFrame { Error = $"{error}；动作结果不确定，{(confirmed ? "已确认清理租约" : "未确认释放，等待代理本地清理")}",
                DeliveryUncertain = true, CleanupConfirmed = confirmed };
        }
        finally { session.WindowInputGate.Release(); }
    }

    private bool IsCurrent(AgentSession session) => ReferenceEquals(_session, session) && session.IsFresh;

    private async Task<McpReplyFrame> CallMcpAsync(AgentSession session, McpCallFrame call, TimeSpan timeout,
        CancellationToken cancellation, Func<bool>? canSend = null)
    {
        if (!IsCurrent(session))
            return new McpReplyFrame { Id = call.Id, Error = $"{_slug} 会话代理连接已更换或已断开" };
        if (!session.SupportsMcpDesktop)
            return new McpReplyFrame { Id = call.Id, Ok = false, Error = $"{_slug} 会话代理需为默认 Rust 3.1.0+（当前 {session.Implementation} {session.Version}），请在设置页重新部署代理" };
        if (string.IsNullOrEmpty(call.Id)) call.Id = Guid.NewGuid().ToString("N")[..12];
        var tcs = new TaskCompletionSource<McpReplyFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!session.PendingMcp.TryAdd(call.Id, tcs))
            return new McpReplyFrame { Id = call.Id, Error = "重复的代理请求 ID" };
        try
        {
            if (!IsCurrent(session)) return new McpReplyFrame { Id = call.Id, Error = "会话代理连接已更换或已断开" };
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            cts.CancelAfter(timeout);
            if (canSend is null) session.Send(call);
            else if (!await session.SendAsync(call, () => IsCurrent(session) && canSend(), cts.Token).ConfigureAwait(false))
                return new McpReplyFrame { Id = call.Id, Error = "窗口输入已停止或代理连接已更换，未派发动作" };
            return await tcs.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return new McpReplyFrame { Id = call.Id, Error = $"代理调用超时：{call.Op}", DeliveryUncertain = true };
        }
        catch (Exception ex) { return new McpReplyFrame { Id = call.Id, Error = ex.Message, DeliveryUncertain = true }; }
        finally { session.PendingMcp.TryRemove(call.Id, out _); }
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { /* 忽略 */ }
        try { _listener?.Stop(); } catch { /* 忽略 */ }
        _session?.Close("服务端关闭");
        try { _acceptTask?.Wait(TimeSpan.FromSeconds(2)); } catch { /* 忽略 */ }
        _cts?.Dispose();
    }

    private sealed class AgentSession
    {
        private DateTime _lastMessageAt = DateTime.Now;
        private readonly AgentFrameWriter _writer;

        public AgentSession(TcpClient tcp, NetworkStream stream, AgentFrameWriter writer, HelloFrame hello)
        {
            Tcp = tcp;
            Reader = new AgentFrameReader(stream);
            _writer = writer;
            Version = hello.AgentVersion;
            Implementation = hello.Impl;
            Integrity = hello.Integrity;
            Pid = hello.Pid;
            WindowsSession = hello.SessionId;
            LastCommandId = hello.LastCommandId;
            LastPhase = hello.LastPhase;
            SupportsPause = hello.SupportsPause;
        }

        public TcpClient Tcp { get; }
        public string Generation { get; } = Guid.NewGuid().ToString("N");
        public int WindowsSession { get; }
        public SemaphoreSlim WindowCaptureGate { get; } = new(1, 1);
        public bool SupportsMcpDesktop => string.Equals(Implementation, "rust", StringComparison.OrdinalIgnoreCase)
            && System.Version.TryParse(Version, out var version) && version >= new System.Version(3, 1, 0);
        public bool WindowCaptureNegotiated { get; set; }
        public SemaphoreSlim WindowInputGate { get; } = new(1, 1);
        public volatile bool WindowInputNegotiated;
        public volatile bool V2Available;
        public volatile string? V2Binding;
        public volatile bool ActivationInFlight;
        public int WindowInputStopEpoch;
        private volatile bool _aborted;
        public ConcurrentDictionary<string, TaskCompletionSource<McpReplyFrame>> PendingMcp { get; } = new(StringComparer.Ordinal);

        public void FailPendingMcp()
        {
            foreach (var pair in PendingMcp)
                if (PendingMcp.TryRemove(pair.Key, out var waiter))
                    waiter.TrySetResult(new McpReplyFrame { Id = pair.Key, Error = "会话代理连接已断开" });
        }
        public AgentFrameReader Reader { get; }
        public string Version { get; }
        public string Implementation { get; }
        public string Integrity { get; }
        public int Pid { get; }
        public string LastCommandId { get; }
        public string LastPhase { get; }
        public bool SupportsPause { get; }
        public StatusFrame? LastStatus { get; set; }

        /// <summary>
        /// 最近一条 `ack`。代理拒收（"上一轮还没跑完"）只体现在这里 ——
        /// 不记下来的话，用户看到的是"点了开始但界面一动不动"，而日志里什么都没有。
        /// </summary>
        public AckFrame? LastAck { get; set; }

        public bool IsFresh => !_aborted && DateTime.Now - _lastMessageAt <= TimeSpan.FromSeconds(20);

        public void Touch() => _lastMessageAt = DateTime.Now;

        public void Send(AgentFrame frame) => _writer.Write(frame);
        public Task<bool> SendAsync(AgentFrame frame, Func<bool> canSend, CancellationToken cancellation) =>
            _writer.WriteAsync(frame, canSend, Abort, cancellation);

        private void Abort()
        {
            _aborted = true;
            try { Tcp.Dispose(); } catch { /* 忽略 */ }
        }

        public void RecordTerminal(string id, string phase)
        {
            // 只记最近一次终态，用于用户重复下发同一批次时的提示。
            if (id.Length == 0) return;
            LastCommandIdField = id;
            LastPhaseField = phase;
        }

        public string LastCommandIdField { get; private set; } = "";
        public string LastPhaseField { get; private set; } = "";

        public void Close(string reason)
        {
            try { _writer.TryWrite(new ByeFrame { Reason = reason }); } catch { /* 忽略 */ }
            Abort();
        }
    }
}
