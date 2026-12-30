using System;
using System.Collections.Generic;
using System.Linq;
using Yomori.Models;
using Yomori.UseCases.Configuration;

namespace Yomori.UseCases.Editing;

// 弹窗只读这些值，不持有可编辑的通道或任务。
internal sealed record ChannelRemovalPrompt(string ChannelName, IReadOnlyList<string> TaskNames,
    IReadOnlyList<KeyValuePair<string, string>> Targets);

internal enum ChannelRemovalResult { Cancelled, Stale, Applied, SaveFailed, RestoreFailed }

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
    internal int AssociatedTaskCount => _rows.Count(row => SameId(row.ChannelId, _source.Id));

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

    internal ChannelRemovalResult Commit(string? target, IList<TaskConfig> tasks, List<RdpChannel> channels,
        int revision, bool busy, ConfigSaveCoordinator save, Action restoreSelection, bool deleteAssociated = false)
    {
        if (_consumed) return ChannelRemovalResult.Stale;
        _consumed = true; // 集合通知可能同步重入；取消或过期的计划也不可复用。
        if (target is null) return ChannelRemovalResult.Cancelled;
        if (busy || revision != _revision || !_source.IsCurrent(channels)) return ChannelRemovalResult.Stale;

        // Cascading removal is an explicit protocol operation, never an ID supplied by the caller.
        var keep = deleteAssociated || target == TaskScopePlanner.KeepOrphan;
        if (!keep && target != TaskScopePlanner.LocalScopeId &&
            (!_targets.TryGetValue(target, out var destination) || !destination.IsCurrent(channels)))
            return ChannelRemovalResult.Stale;

        bool Affected(string id) => SameId(id, _source.Id) || (!keep && SameId(id, target));
        var expected = _rows.Where(row => Affected(row.ChannelId));
        var current = tasks.Where(t => Affected(t.ChannelId)).Select(Row.Capture);
        if (!expected.SequenceEqual(current)) return ChannelRemovalResult.Stale;

        var index = channels.IndexOf(_source.Channel);
        var before = tasks.Select((task, position) => (task, position, task.ChannelId, task.Order)).ToArray();
        var sourceTasks = TaskScopePlanner.TasksForScope(tasks, _source.Id);
        var removed = new HashSet<TaskConfig>(ReferenceEqualityComparer.Instance);
        TaskConfig? created = null;
        var result = save.TrySaveEdit("channel.remove", Guid.NewGuid().ToString("N"), Apply, Rollback,
            syncStartup: !deleteAssociated);
        return result.Succeeded ? ChannelRemovalResult.Applied : result.FailureStage == ConfigEditFailureStage.Rollback
            ? ChannelRemovalResult.RestoreFailed : ChannelRemovalResult.SaveFailed;

        void Apply()
        {
            foreach (var task in sourceTasks)
            {
                if (deleteAssociated || TaskTypeResolver.IsFinish(task)) Remove(task);
                else if (!keep) task.ChannelId = target;
            }
            if (!keep && Prompt.TaskNames.Count != 0)
            {
                // Plan finish membership on a separate list. Record identities before notifying the live collection.
                var draft = tasks.ToList();
                created = TaskScopePlanner.EnsureFinishTask(draft, target, channels, out var duplicates);
                foreach (var extra in duplicates) Remove(extra);
                if (created is not null) tasks.Add(created);
                TaskScopePlanner.NormalizeOrdersByChannel(tasks, channels);
            }
            if (index < 0 || index >= channels.Count || !ReferenceEquals(channels[index], _source.Channel))
                throw new InvalidOperationException("通道列表已变化。");
            channels.RemoveAt(index);
        }

        void Remove(TaskConfig task)
        {
            removed.Add(task);
            tasks.Remove(task);
        }

        void Rollback()
        {
            Exception? first = null;
            void Restore(Action action)
            {
                var error = TaskEditRollback.RestoreItem(action);
                first ??= error;
            }
            if (!channels.Contains(_source.Channel)) Restore(() => channels.Insert(index, _source.Channel));
            if (created is not null && tasks.Contains(created)) Restore(() => tasks.Remove(created));
            foreach (var row in before)
            {
                if (removed.Contains(row.task) && !tasks.Contains(row.task))
                    Restore(() => tasks.Insert(Math.Min(row.position, tasks.Count), row.task));
                if (!keep && SameId(row.ChannelId, _source.Id) && row.task.ChannelId == target)
                    Restore(() => row.task.ChannelId = row.ChannelId);
                if (row.task.Order != row.Order) Restore(() => row.task.Order = row.Order);
            }
            Restore(restoreSelection);
            if (first is not null) throw new InvalidOperationException("通道删除回滚通知失败。", first);
        }
    }
}
