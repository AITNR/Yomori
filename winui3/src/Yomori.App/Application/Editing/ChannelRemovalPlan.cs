using System;
using System.Collections.Generic;
using System.Linq;
using Yomori.Models;

namespace Yomori.UseCases.Editing;

// 弹窗只读这些值，不持有可编辑的通道或任务。
internal sealed record ChannelRemovalPrompt(string ChannelName, IReadOnlyList<string> TaskNames,
    IReadOnlyList<KeyValuePair<string, string>> Targets);

internal enum ChannelRemovalResult { Cancelled, Stale, Applied }

/// <summary>只在配置所属线程使用。等待用户选择期间不摘收尾行，也不触发自动保存。</summary>
internal sealed class ChannelRemovalPlan
{
    // 导入或重建可能复用 ID；编辑也可能在同一实例上改变目标。
    private sealed record Endpoint(RdpChannel Channel, string Id, string Name, string Host, string User,
        int Port, string Bridge, bool Enabled)
    {
        internal static Endpoint Capture(RdpChannel c) =>
            new(c, c.Id, c.DisplayName, c.Host, c.User, c.AgentPort, c.BridgePath, c.Enabled);

        internal bool IsCurrent(IReadOnlyList<RdpChannel> channels) =>
            channels.Count(c => SameId(c.Id, Id)) == 1 && channels.Any(c => ReferenceEquals(c, Channel)) &&
            Capture(Channel) == this;
    }

    private sealed record Row(TaskConfig Task, string ChannelId, int Order, string Kind, string Name,
        bool Enabled, string FinishAction, int WaitSeconds, string WaitTiming, string Path, string Args)
    {
        internal static Row Capture(TaskConfig t) => new(t, t.ChannelId, t.Order, t.TaskKind, t.DisplayName,
            t.Enabled, t.PostTaskAction, t.WaitSeconds, t.WaitTiming, t.ScriptPath, t.Args);
    }

    private readonly Endpoint _source;
    private readonly Dictionary<string, Endpoint> _targets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Row[] _rows;
    private readonly int _revision;
    private bool _consumed;

    internal ChannelRemovalPrompt Prompt { get; }

    private static bool SameId(string a, string b) => string.Equals(TaskScopePlanner.NormalizeId(a),
        TaskScopePlanner.NormalizeId(b), StringComparison.OrdinalIgnoreCase);

    internal static ChannelRemovalPlan? Prepare(RdpChannel source, IList<TaskConfig> tasks,
        IReadOnlyList<RdpChannel> channels, int revision)
    {
        var endpoint = Endpoint.Capture(source);
        if (string.IsNullOrWhiteSpace(source.Id) || !endpoint.IsCurrent(channels)) return null;
        return new ChannelRemovalPlan(endpoint, tasks, channels, revision);
    }

    private ChannelRemovalPlan(Endpoint source, IList<TaskConfig> tasks, IReadOnlyList<RdpChannel> channels, int revision)
    {
        _source = source;
        _revision = revision;
        _rows = tasks.Select(Row.Capture).ToArray();
        var names = TaskScopePlanner.TasksForScope(tasks, source.Id)
            .Where(t => !TaskTypeResolver.IsFinish(t)).Select(t => t.DisplayName).ToList();
        var choices = new List<KeyValuePair<string, string>> { new(TaskScopePlanner.LocalScopeId, "本地执行（当前会话）") };
        foreach (var group in channels.GroupBy(c => TaskScopePlanner.NormalizeId(c.Id), StringComparer.OrdinalIgnoreCase))
        {
            var id = group.Key;
            // 停用的通道仍可编排；未知、重复和保留 ID 不作为改派目标。
            if (id.Length == 0 || SameId(id, source.Id) || SameId(id, TaskScopePlanner.KeepOrphan) || group.Count() != 1)
                continue;
            var channel = group.Single();
            _targets.Add(id, Endpoint.Capture(channel));
            choices.Add(new(id, channel.DisplayName));
        }
        choices.Add(new(TaskScopePlanner.KeepOrphan, "保持未知（这些任务本轮不执行）"));
        Prompt = new ChannelRemovalPrompt(source.Name, names.AsReadOnly(), choices.AsReadOnly());
    }

    internal ChannelRemovalResult TryApplyTasks(string? target, IList<TaskConfig> tasks,
        IReadOnlyList<RdpChannel> channels, int revision, bool busy)
    {
        if (_consumed) return ChannelRemovalResult.Stale;
        _consumed = true; // 集合通知可能同步重入；取消或过期的计划也不可复用。
        if (target is null) return ChannelRemovalResult.Cancelled;
        if (busy || revision != _revision || !_source.IsCurrent(channels)) return ChannelRemovalResult.Stale;

        var keep = target == TaskScopePlanner.KeepOrphan;
        if (!keep && target != TaskScopePlanner.LocalScopeId &&
            (!_targets.TryGetValue(target, out var destination) || !destination.IsCurrent(channels)))
            return ChannelRemovalResult.Stale;

        bool Affected(string id) => SameId(id, _source.Id) || (!keep && SameId(id, target));
        var expected = _rows.Where(row => Affected(row.ChannelId));
        var current = tasks.Where(t => Affected(t.ChannelId)).Select(Row.Capture);
        if (!expected.SequenceEqual(current)) return ChannelRemovalResult.Stale;

        // 所有检查结束才开始改动。宿主随后在同一线程删除通道、保存并刷新。
        var sourceTasks = TaskScopePlanner.TasksForScope(tasks, _source.Id);
        foreach (var task in sourceTasks)
        {
            if (TaskTypeResolver.IsFinish(task)) tasks.Remove(task);
            else if (!keep) task.ChannelId = target;
        }
        if (!keep && Prompt.TaskNames.Count != 0)
        {
            TaskScopePlanner.EnsureFinishTask(tasks, target, channels);
            TaskScopePlanner.NormalizeOrdersByChannel(tasks, channels);
        }
        return ChannelRemovalResult.Applied;
    }
}
