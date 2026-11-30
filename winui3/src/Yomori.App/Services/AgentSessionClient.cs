// -*- coding: utf-8 -*-
// 代理侧 TCP 会话客户端（P0.5b）。
//
// 三条纪律：
//   1. 读 socket 的线程只做「解析 → 投递」，绝不参与任务执行；
//      否则任务一卡（等启动确认、清理进程树），stop 就进不来。
//   2. 写端只有一个出口（AgentFrameWriter 内部加锁），多线程直接写会把两行 JSON 交叉。
//   3. 读不到 agent.key 就不连接，绝不退化成无密码直连。

using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Yomori.Models;

namespace Yomori.Services;

public sealed class AgentSessionClient : IDisposable
{
    private const int ReconnectMinMs = 3000;
    private const int ReconnectMaxMs = 10000;
    private const int HandshakeTimeoutMs = 5000;
    private const string HeartbeatReason = "心跳";

    private readonly string _host;
    private readonly int _port;
    private readonly string _keyPath;
    private readonly string _slug;
    private readonly string _user;
    private readonly string _agentVersion;
    private readonly string _impl;
    private readonly string _integrity;
    private readonly Action<string> _log;

    private readonly Channel<CommandFrame> _commands = Channel.CreateUnbounded<CommandFrame>();
    private readonly Channel<StopFrame> _stops = Channel.CreateUnbounded<StopFrame>();

    private TcpClient? _tcp;
    private NetworkStream? _stream;
    private AgentFrameReader? _reader;
    private AgentFrameWriter? _writer;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private volatile bool _connected;

    /// <summary>最近一次指令 ID 与终态，重连时随 hello 上报，用于幂等提示。</summary>
    private string _lastCommandId = "";
    private string _lastPhase = "";

    public AgentSessionClient(
        string host, int port, string keyPath, string slug, string user,
        string agentVersion, string impl, string integrity, Action<string> log)
    {
        _host = host;
        _port = port;
        _keyPath = keyPath;
        _slug = slug;
        _user = user;
        _agentVersion = agentVersion;
        _impl = impl;
        _integrity = integrity;
        _log = log;
    }

    public ChannelReader<CommandFrame> Commands => _commands.Reader;
    public ChannelReader<StopFrame> Stops => _stops.Reader;
    public bool IsConnected => _connected;

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _loopTask = Task.Factory.StartNew(
            () => RunLoopAsync(_cts!.Token).GetAwaiter().GetResult(),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    public void RecordTerminal(string commandId, string phase)
    {
        _lastCommandId = commandId;
        _lastPhase = phase;
    }

    private async Task RunLoopAsync(CancellationToken token)
    {
        var delayMs = ReconnectMinMs;
        var retryLogged = 0;

        while (!token.IsCancellationRequested)
        {
            try
            {
                var key = AgentKeyStore.ReadKey(_keyPath);
                if (key is null)
                {
                    _log("未配置代理连接密码，停止连接主控（agent.key 缺失或格式错误）。");
                    return;
                }

                await ConnectAndAuthenticateAsync(key, token).ConfigureAwait(false);
                delayMs = ReconnectMinMs;
                retryLogged = 0;
                _connected = true;
                _log($"已连接主控 {_host}:{_port}（{_impl} {_agentVersion}，{_integrity}）。");

                await ReadLoopAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _connected = false;
                if (retryLogged < 5)
                {
                    _log($"连接主控失败：{ex.GetType().Name}: {ex.Message}；{delayMs / 1000} 秒后重试。");
                    retryLogged++;
                }
            }
            finally
            {
                CloseSocket();
            }

            if (token.IsCancellationRequested) break;
            await Task.Delay(delayMs, token).ConfigureAwait(false);
            delayMs = Math.Min(delayMs * 2, ReconnectMaxMs);
        }
    }

    private async Task ConnectAndAuthenticateAsync(string key, CancellationToken token)
    {
        _tcp = new TcpClient();
        using var timeout = new CancellationTokenSource(HandshakeTimeoutMs);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        await _tcp.ConnectAsync(_host, _port, linked.Token).ConfigureAwait(false);

        _stream = _tcp.GetStream();
        _reader = new AgentFrameReader(_stream);
        _writer = new AgentFrameWriter(_stream);
        // 握手消息（auth/hello）也要走 Send，连接建立后就必须允许写；
        // 放在握手全部成功之后再置位会把 auth/hello 自己丢掉。
        _connected = true;

        var challenge = await Task.Run(() => _reader.ReadFrame(), linked.Token).ConfigureAwait(false);
        if (challenge is not ChallengeFrame challengeFrame)
            throw new InvalidDataException("握手首帧不是 challenge");

        var nonce = Convert.FromBase64String(challengeFrame.Nonce);
        var agentNonce = RandomNumberGenerator.GetBytes(16);
        var mac = AgentKeyStore.ComputeMac(key, nonce, agentNonce);

        Send(new AuthFrame
        {
            Mac = Convert.ToBase64String(mac),
            AgentNonce = Convert.ToBase64String(agentNonce),
        });

        // 协议顺序：challenge → auth → hello → hello_ok（见 docs/agent-protocol.md §4.1）。
        Send(new HelloFrame
        {
            AgentVersion = _agentVersion,
            Impl = _impl,
            User = _user,
            SessionId = CurrentSessionId(),
            Integrity = _integrity,
            Pid = System.Environment.ProcessId,
            LastCommandId = _lastCommandId,
            LastPhase = _lastPhase,
        });

        var reply = await Task.Run(() => _reader.ReadFrame(), linked.Token).ConfigureAwait(false);
        if (reply is HelloRejectFrame reject)
            throw new InvalidDataException($"主控拒绝代理连接：{reject.Reason}");
        if (reply is not HelloOkFrame)
            throw new InvalidDataException("握手回应不是 hello_ok");
    }

    private async Task ReadLoopAsync(CancellationToken token)
    {
        var reader = _reader!;
        while (!token.IsCancellationRequested)
        {
            var frame = await Task.Run(() => reader.ReadFrame(), token).ConfigureAwait(false);
            if (frame is null) return;

            switch (frame)
            {
                case CommandFrame command:
                    // 只投递，不在读线程执行任务。
                    await _commands.Writer.WriteAsync(command, token).ConfigureAwait(false);
                    break;
                case StopFrame stop:
                    await _stops.Writer.WriteAsync(stop, token).ConfigureAwait(false);
                    break;
                case PingFrame ping:
                    Send(new PingFrame { Type = AgentMessageTypes.Pong, T = ping.T });
                    break;
                case ByeFrame bye:
                    _log($"主控结束会话：{bye.Reason}");
                    return;
                default:
                    _log($"忽略未预期的协议消息：{frame.Type}");
                    break;
            }
        }
    }

    public void Send(AgentFrame frame)
    {
        var writer = _writer;
        if (writer is null || !_connected)
        {
            _log($"丢弃协议消息 {frame.GetType().Name}：会话未连接。");
            return;
        }

        try
        {
            writer.Write(frame);
        }
        catch (Exception ex)
        {
            _connected = false;
            _log($"发送协议消息 {frame.GetType().Name} 失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    public void SendAck(string id, bool ok) =>
        Send(new AckFrame { Id = id, Ok = ok });

    public void SendStatus(StatusFrame status) => Send(status);

    public void SendLogs(IEnumerable<LogFrame> logs)
    {
        foreach (var log in logs) Send(log);
    }

    private void CloseSocket()
    {
        _connected = false;
        try { _tcp?.Dispose(); } catch { /* 忽略 */ }
        _tcp = null;
        _stream = null;
        _reader = null;
        _writer = null;
    }

    private static int CurrentSessionId()
    {
        try
        {
            var id = System.Diagnostics.Process.GetCurrentProcess().SessionId;
            return id < 0 ? 0 : id;
        }
        catch
        {
            return 0;
        }
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { /* 忽略 */ }
        CloseSocket();
        try { _loopTask?.Wait(TimeSpan.FromSeconds(2)); } catch { /* 忽略 */ }
        _cts?.Dispose();
    }
}
