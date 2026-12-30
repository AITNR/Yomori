using System;
using System.Collections.Generic;
using System.Linq;
using Yomori.Models;
using Yomori.UseCases.Editing;

namespace Yomori.UseCases.Runs;

internal interface IMcpQueueHost
{
    IReadOnlyList<RdpChannel> Channels { get; }
    IReadOnlyList<TaskConfig> ConfiguredTasks { get; }
    bool IsRunning { get; }
    bool StartPending { get; }
    RunEvidence? Evidence => null;
    string CurrentTask { get; }
    string Progress { get; }
    bool RequestStop(string? channel, bool scriptOnly);
}

internal sealed record QueueRow(int Index, string? TaskId, string Name, bool Enabled, string Kind,
    string ChannelId, string Channel, string Path, string Args, bool UseArgs, string Badge);
internal sealed record QueueSnapshot(bool IsRunning, string CurrentTask, string Progress, IReadOnlyList<QueueRow> Rows);
internal sealed record QueueEdit(string? TaskId, string Name, bool Enabled, string ChannelId, string Channel);

internal interface IMcpQueue
{
    RunEvidence? Evidence { get; }
    (string? Id, string? Error) Resolve(string query);
    QueueSnapshot Read(bool summary = false);
    (QueueEdit? Value, string? Error) Toggle(string query, string? channel, bool enabled);
    (bool Requested, bool IsRunning) Stop(string? channel, bool scriptOnly);
}

// The transport dispatches each request to the configuration owner as a single synchronous action.
internal sealed class McpQueue(IMcpQueueHost host, ApplyTaskToggles editor) : IMcpQueue
{
    public (string? Id, string? Error) Resolve(string query) => McpChannelQuery.Resolve(host.Channels, query);

    public RunEvidence? Evidence => host.Evidence;
    public QueueSnapshot Read(bool summary = false)
    {
        var rows = LegacyQueueQuery.Ordinary(host.ConfiguredTasks).Select((t, i) =>
            new QueueRow(i + 1, t.McpTaskId, t.DisplayName, t.Enabled, t.TaskKind, t.ChannelId,
                summary ? "" : t.ChannelDisplay, summary ? "" : t.ScriptPath, summary ? "" : t.Args,
                !summary && t.UseArgs, summary ? "" : t.BadgeText)).ToArray();
        return new(host.IsRunning, host.CurrentTask, host.Progress, Array.AsReadOnly(rows));
    }

    public (QueueEdit? Value, string? Error) Toggle(string query, string? channel, bool enabled)
    {
        var candidates = LegacyQueueQuery.Ordinary(host.ConfiguredTasks).ToArray();
        var hit = LegacyQueueQuery.Find(candidates, query, channel);
        if (hit is null) return (null, $"找不到任务「{query}」");
        var previous = hit.Enabled;
        if (previous != enabled)
        {
            var result = editor.Apply([new TaskToggleChange(hit, enabled, previous)], Guid.NewGuid().ToString("N"));
            if (!result.Succeeded) return (null, result.FailureReason switch
            {
                TaskToggleFailureReason.Running => "任务运行中，不能更改任务开关。",
                TaskToggleFailureReason.ConfigInProgress => "配置正在更新，请稍后重试。",
                TaskToggleFailureReason.InvalidTask => "任务已变化，请刷新列表。",
                _ => "任务开关保存失败，请检查配置文件后重试。",
            });
        }
        return (new(hit.McpTaskId, hit.DisplayName, enabled, hit.ChannelId, hit.ChannelDisplay), null);
    }

    public (bool Requested, bool IsRunning) Stop(string? channel, bool scriptOnly)
    {
        var requested = (host.IsRunning || host.StartPending) && host.RequestStop(channel, scriptOnly);
        return (requested, host.IsRunning);
    }
}
