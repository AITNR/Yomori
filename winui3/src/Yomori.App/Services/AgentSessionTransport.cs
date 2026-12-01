// -*- coding: utf-8 -*-
// 把 RdpAgentRunner 现有的状态/日志/统计写入调用翻译成协议消息（P0.5b）。
//
// 这一层刻意保留 RdpStatus 作为内存中的状态累加器：事件、进度、候选进程都是
// 在几十处回调里逐条累加的，直接改成每次构造 StatusFrame 会漏字段。
// 与文件桥的区别只是"最后一步不写盘，改成发消息"。

using Yomori.Models;

namespace Yomori.Services;

public sealed class AgentSessionTransport
{
    private readonly AgentSessionClient _client;
    private readonly object _statusGate = new();
    private RdpStatus _status = new();

    public AgentSessionTransport(AgentSessionClient client) => _client = client;

    /// <summary>最近一次指令 ID 与终态，供 hello 上报。</summary>
    public string LastCommandId { get; private set; } = "";

    public string LastPhase { get; private set; } = "";

    public void ResetForCommand(string id, string user)
    {
        lock (_statusGate)
        {
            _status = new RdpStatus
            {
                CommandId = id,
                AgentUser = user,
                AgentVersion = AgentVersionInfo.Current,
                LiveLogProtocol = RdpLiveLogProtocol.Current,
            };
        }
        LastCommandId = id;
        LastPhase = "";
    }

    public void UpdateStatus(Func<RdpStatus, RdpStatus> mutator)
    {
        StatusFrame frame;
        lock (_statusGate)
        {
            var next = mutator(_status);
            _status = next;
            frame = ToFrame(next);
        }
        _client.SendStatus(frame);
    }

    public void RecordTerminal(string phase)
    {
        LastPhase = phase;
        _client.RecordTerminal(LastCommandId, phase);
    }

    /// <summary>实时日志改为逐条推送，不再有字节偏移与归档文件。</summary>
    public bool SendLiveLogs(IEnumerable<RdpLiveLog> logs)
    {
        var frames = new List<LogFrame>();
        foreach (var log in logs)
        {
            frames.Add(new LogFrame
            {
                Id = log.CommandId,
                Seq = log.Seq,
                Time = log.Time,
                TaskName = log.TaskName,
                Message = log.Message,
                Level = log.Level,
                IsAbnormal = log.IsAbnormal,
                Compact = log.Compact,
                Kind = log.Kind,
            });
        }
        _client.SendLogs(frames);
        return true;
    }

    /// <summary>统计快照整批发给主控，由主控落盘。</summary>
    public bool SendStats(IReadOnlyDictionary<string, RuntimeHistoryItem> history)
    {
        var records = new List<StatsRecord>();
        foreach (var pair in history)
        {
            records.Add(StatsRecord.From(pair.Key, pair.Value));
        }

        _client.Send(new StatsFrame
        {
            Id = LastCommandId,
            Records = records,
        });
        return true;
    }

    public static StatusFrame ToFrame(RdpStatus status) => new()
    {
        Id = status.CommandId,
        AgentUser = status.AgentUser,
        AgentVersion = status.AgentVersion,
        Phase = status.Phase,
        StatusText = status.StatusText,
        CurrentTask = status.CurrentTask,
        Progress = status.Progress,
        Total = status.Total,
        ElapsedSeconds = status.ElapsedSeconds,
        UpdatedAt = status.UpdatedAt,
        Machine = status.Machine,
        Events = status.Events.Take(500).ToList(),
        LiveLogProtocol = status.LiveLogProtocol,
        LiveLogError = status.LiveLogError,
        CandidateProcesses = status.CandidateProcesses.ToList(),
    };
}
