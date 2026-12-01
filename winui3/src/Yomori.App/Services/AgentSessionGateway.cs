// -*- coding: utf-8 -*-
// TCP 会话版通道网关（P0.5d）：把 RdpChannelSession 的「读写一次任务」调用
// 翻译成 AgentSessionServer 的收发消息，行为语义与 RdpBridge 对齐。
//
// 与文件桥的三点差别：
//   1. 不再有字节偏移：实时日志按 Seq 游标消费，TryReadLiveLogs 的 byteOffset
//      参数被复用为「已消费的最大 Seq」，调用方不需要知道。
//   2. status 只保留最近一帧（代理侧 StatusFrame 自带完整事件表，会话层按 Seq 去重）。
//   3. stats / shot 由主控在收到消息时落盘，不再从共享目录扫文件。

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Channels;
using Yomori.Models;

namespace Yomori.Services;

public sealed class AgentSessionGateway : IRdpChannelGateway, IDisposable
{
    private readonly AgentSessionServer _server;
    private readonly string _endpoint;
    private readonly int _port;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();

    private string _currentId = string.Empty;
    private StatusFrame? _latestStatus;
    private readonly Queue<LogFrame> _logs = new();
    private readonly Queue<StatsFrame> _stats = new();
    private readonly Queue<ShotFrame> _shots = new();
    private long _lastLogSeq;
    private Task? _pumpTask;
    private readonly Action<StatsFrame>? _statsSink;
    private readonly Action<ShotFrame>? _shotSink;

    /// <param name="statsSink">收到统计帧时的落盘回调（主控负责，见决策 10）。</param>
    /// <param name="shotSink">收到超时截图的落盘回调。</param>
    public AgentSessionGateway(
        AgentSessionServer server,
        string endpoint,
        int port,
        Action<StatsFrame>? statsSink = null,
        Action<ShotFrame>? shotSink = null)
    {
        _server = server;
        _endpoint = endpoint;
        _port = port;
        _statsSink = statsSink;
        _shotSink = shotSink;
        _pumpTask = Task.Run(() => PumpAsync(_cts.Token));
    }

    public AgentSessionServer Server => _server;

    public int Port => _port;

    /// <summary>会话是否建立且 20 秒内有消息（开跑闸门的唯一在线判据）。</summary>
    public bool IsOnline => _server.IsOnline;

    public string LastError { get; private set; } = string.Empty;

    public string CommandPath => $"TCP 会话 {_endpoint}";

    public void EnsureDirectory()
    {
        // TCP 没有共享目录；保留方法只为与文件桥同接口。
    }

    public bool WriteCommand(RdpCommand command)
    {
        LastError = string.Empty;
        if (!_server.IsOnline)
        {
            LastError = $"目标会话的代理未连接（{_endpoint}）。请确认代理已启动并完成认证。";
            return false;
        }

        var frame = new CommandFrame
        {
            Id = command.Id,
            CreatedAt = command.CreatedAt,
            ControllerUser = command.ControllerUser,
            Tasks = new List<TaskConfig>(),
            ShutdownAfterDone = command.ShutdownAfterDone,
            ShutdownDelaySeconds = command.ShutdownDelaySeconds,
            EnableTimeoutScreenshot = command.EnableTimeoutScreenshot,
            PreWaitDoneForOrder = command.PreWaitDoneForOrder,
            NotifyOnTaskDone = false,
            NotifyOnAllDone = false,
        };
        foreach (var task in command.Tasks)
        {
            frame.Tasks.Add(task.Clone());
        }

        if (!_server.SendCommand(frame))
        {
            LastError = $"向代理 {_endpoint} 下发指令失败：会话已断开。";
            return false;
        }

        return true;
    }

    public void ResetStatus(string commandId)
    {
        lock (_gate)
        {
            _currentId = commandId ?? string.Empty;
            _latestStatus = null;
            _logs.Clear();
            _lastLogSeq = 0;
        }
        LastError = string.Empty;
    }

    public RdpStatus? TryReadStatus()
    {
        lock (_gate)
        {
            var frame = _latestStatus;
            if (frame is null || !string.Equals(frame.Id, _currentId, System.StringComparison.Ordinal))
            {
                return null;
            }

            return new RdpStatus
            {
                CommandId = frame.Id,
                AgentUser = frame.AgentUser,
                AgentVersion = frame.AgentVersion,
                Phase = frame.Phase,
                StatusText = frame.StatusText,
                CurrentTask = frame.CurrentTask,
                Progress = frame.Progress,
                Total = frame.Total,
                ElapsedSeconds = frame.ElapsedSeconds,
                UpdatedAt = frame.UpdatedAt,
                Machine = frame.Machine,
                Events = new List<RdpTaskEvent>(frame.Events),
                LiveLogProtocol = frame.LiveLogProtocol,
                LiveLogError = frame.LiveLogError,
                CandidateProcesses = new List<RdpCandidateProcess>(frame.CandidateProcesses),
            };
        }
    }

    public bool TryReadLiveLogs(string commandId, ref long byteOffset, out List<RdpLiveLog> logs)
    {
        logs = new List<RdpLiveLog>();
        if (!string.Equals(commandId, _currentId, System.StringComparison.Ordinal)) return false;

        lock (_gate)
        {
            var seq = byteOffset;
            foreach (var frame in _logs)
            {
                if (!string.Equals(frame.Id, _currentId, System.StringComparison.Ordinal)) continue;
                if (frame.Seq <= seq) continue;
                seq = frame.Seq;
                logs.Add(new RdpLiveLog
                {
                    CommandId = frame.Id,
                    Seq = frame.Seq,
                    Time = frame.Time,
                    TaskName = frame.TaskName,
                    Message = frame.Message,
                    Level = frame.Level,
                    IsAbnormal = frame.IsAbnormal,
                    Compact = frame.Compact,
                    Kind = frame.Kind,
                });
            }

            _lastLogSeq = Math.Max(_lastLogSeq, seq);
            byteOffset = _lastLogSeq;
            return logs.Count > 0 || _latestStatus is not null;
        }
    }

    public bool WriteStop(string commandId, bool emergency)
    {
        LastError = string.Empty;
        if (!_server.SendStop(commandId, emergency))
        {
            LastError = $"向代理 {_endpoint} 下发停止失败：会话已断开。";
            return false;
        }

        return true;
    }

    /// <summary>取出本轮到达的统计快照（由主控落盘）。</summary>
    public List<StatsFrame> DrainStats()
    {
        lock (_gate)
        {
            var result = new List<StatsFrame>(_stats);
            _stats.Clear();
            return result;
        }
    }

    /// <summary>取出本轮到达的超时截图（由主控落盘）。</summary>
    public List<ShotFrame> DrainShots()
    {
        lock (_gate)
        {
            var result = new List<ShotFrame>(_shots);
            _shots.Clear();
            return result;
        }
    }

    private async Task PumpAsync(CancellationToken token)
    {
        try
        {
            var statuses = ReadAllAsync(_server.Statuses, token);
            var logs = ReadAllAsync(_server.Logs, token);
            var stats = ReadAllAsync(_server.Stats, token);
            var shots = ReadAllAsync(_server.Shots, token);
            await Task.WhenAll(statuses, logs, stats, shots).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
    }

    private async Task ReadAllAsync<T>(ChannelReader<T> reader, CancellationToken token)
    {
        await foreach (var frame in reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            // 落盘在锁外做：文件 IO 不能占着 _gate，否则 1 Hz 的状态读取会被磁盘拖住。
            StatsFrame? statsToSave = null;
            ShotFrame? shotToSave = null;

            lock (_gate)
            {
                switch (frame)
                {
                    case StatusFrame status:
                        _latestStatus = status;
                        break;
                    case LogFrame log:
                        _logs.Enqueue(log);
                        while (_logs.Count > 4000) _logs.Dequeue();
                        break;
                    case StatsFrame stats:
                        _stats.Enqueue(stats);
                        while (_stats.Count > 16) _stats.Dequeue();
                        statsToSave = stats;
                        break;
                    case ShotFrame shot:
                        _shots.Enqueue(shot);
                        while (_shots.Count > 16) _shots.Dequeue();
                        shotToSave = shot;
                        break;
                }
            }

            try
            {
                if (statsToSave is not null) _statsSink?.Invoke(statsToSave);
                if (shotToSave is not null) _shotSink?.Invoke(shotToSave);
            }
            catch
            {
                // 回调失败绝不能把泵线程带走：它一死，整条通道就再也不更新状态了。
            }
        }
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { /* 忽略 */ }
        try { _pumpTask?.Wait(TimeSpan.FromSeconds(2)); } catch { /* 忽略 */ }
        _cts.Dispose();
    }
}
