using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.UseCases.Runs;

internal interface IMcpTaskStart
{
    McpStartResult Start(string? channel, IReadOnlyList<string>? queries);
}

// Selection errors are RPC errors; a valid request may still be refused by the execution host.
internal sealed record McpStartResult(bool Started, string Message, IReadOnlyList<string> Channels,
    bool IsRunning, string StatusText, bool InvalidSelection = false, string? BatchId = null);

internal interface IMcpStartHost : IChannelControlAccess
{
    IReadOnlyList<RdpChannel> Channels { get; }
    IReadOnlyList<TaskConfig> ConfiguredTasks { get; }
    IReadOnlyList<TaskConfig> Queue { get; }
    bool RdpEnabled { get; }
    bool LocalEnabled { get; }
    bool TransferBusy { get; }
    bool StartPending { get; }
    string? AcceptedBatchId => null;
    bool IsRunning { get; }
    bool Stopping { get; }
    string StatusText { get; }
    bool IsActive(string channelId);
    void SaveConfig();
    void RejectCompatibility(TaskCompatibilityIssue issue);
    void StartBatch(ExecutionPlan plan);
    bool Append(ChannelPlan target);
}

// A configured channel and a runtime projection have different types but the same explicit lookup order.
internal static class McpChannelQuery
{
    internal static (string? Id, string? Error) Resolve(IReadOnlyList<RdpChannel> channels, string query)
    {
        var q = query.Trim();
        var all = channels.Where(c => c is not null).ToArray();
        if (all.Length == 0) return (null, "当前未配置任何远程通道");
        var match = McpChannelQuery.Match(all, q, c => c.Id, c => c.DisplayName, c => c.User);
        return match is null ? (null, $"找不到通道「{q}」（可选：{string.Join("、", all.Select(c => c.DisplayName))}）")
            : (match.Id, null);
    }

    internal static T? Match<T>(IReadOnlyList<T> all, string query, Func<T, string> id,
        Func<T, string> name, Func<T, string> user) where T : class =>
        all.FirstOrDefault(c => string.Equals(id(c), query, StringComparison.OrdinalIgnoreCase))
        ?? all.FirstOrDefault(c => string.Equals(name(c), query, StringComparison.OrdinalIgnoreCase))
        ?? all.FirstOrDefault(c => string.Equals(user(c), query, StringComparison.OrdinalIgnoreCase));
}

internal static class LegacyQueueQuery
{
    internal static IEnumerable<TaskConfig> Ordinary(IEnumerable<TaskConfig> tasks) => tasks
        .Where(t => t is not null && !string.Equals(t.TaskKind, TaskKinds.Finish, StringComparison.OrdinalIgnoreCase));

    // list assigns index before filtering or paging. A channel restricts access, never numbering.
    internal static TaskConfig? Find(IReadOnlyList<TaskConfig> ordinary, string query, string? channelId)
    {
        if (query.Length == 0) return null;
        bool InScope(TaskConfig task) => channelId is null ||
            string.Equals(task.ChannelId, channelId, StringComparison.OrdinalIgnoreCase);

        var digits = query[0] is '+' or '-' ? query[1..] : query;
        if (digits.Length > 0 && digits.All(char.IsAsciiDigit))
        {
            // Never reinterpret an invalid index (including overflow) as an ID or name.
            if (!int.TryParse(query, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var index)
                || index < 1 || index > ordinary.Count) return null;
            var task = ordinary[index - 1];
            return InScope(task) ? task : null;
        }

        var scoped = ordinary.Where(InScope);
        return scoped.FirstOrDefault(t => string.Equals(t.McpTaskId, query, StringComparison.OrdinalIgnoreCase))
            ?? scoped.FirstOrDefault(t => string.Equals(t.DisplayName, query, StringComparison.OrdinalIgnoreCase)
                || string.Equals(t.Name, query, StringComparison.OrdinalIgnoreCase));
    }
}

// Called synchronously on the configuration owner thread after transport authorization.
internal sealed class McpTaskStart(IMcpStartHost host) : IMcpTaskStart
{
    public McpStartResult Start(string? channel, IReadOnlyList<string>? queries)
    {
        McpStartResult Invalid(string message) => new(false, message, [], false, "", InvalidSelection: true);
        McpStartResult Reply(bool started, string message, params string[] channels) =>
            new(started, message, Array.AsReadOnly(channels), host.IsRunning, host.StatusText,
                BatchId: started ? host.AcceptedBatchId : null);

        string? channelId = null;
        if (!string.IsNullOrWhiteSpace(channel))
        {
            var resolved = McpChannelQuery.Resolve(host.Channels, channel);
            if (resolved.Error is not null) return Invalid(resolved.Error);
            channelId = resolved.Id;
        }

        var selected = new List<TaskConfig>();
        if (queries is { Count: > 0 })
        {
            var candidates = LegacyQueueQuery.Ordinary(host.ConfiguredTasks).ToArray();
            foreach (var raw in queries)
            {
                var q = (raw ?? string.Empty).Trim();
                var hit = LegacyQueueQuery.Find(candidates, q, channelId);
                if (hit is null) return Invalid($"找不到任务「{q}」");
                if (!selected.Contains(hit)) selected.Add(hit);
            }
        }
        if (host.TransferBusy) return Reply(false, "脚本正在下载或更新，请稍后再启动。");
        if (host.StartPending) return Reply(false, "任务队列正在启动，请稍后再试。");
        var wasRunning = host.IsRunning;
        host.SaveConfig();
        if (host.StartPending || host.TransferBusy || host.IsRunning != wasRunning)
            return Reply(false, "任务队列或脚本状态已变化，请稍后再试。");
        var plan = RdpChannelPlanner.Plan(SelectTasks(host.Queue, channelId, selected), host.Channels,
            host.RdpEnabled, localEnabled: host.LocalEnabled);
        if (plan.IsEmpty) return Reply(false, string.IsNullOrWhiteSpace(channelId)
            ? "当前没有可执行的启用任务。" : $"通道「{channelId}」没有可执行的任务。");
        var blocked = TaskCompatibilityGuard.FirstEnabledIssue(
            plan.LocalTasks.Concat(plan.ToLaunch.SelectMany(entry => entry.Tasks)));
        if (blocked is not null)
        {
            host.RejectCompatibility(blocked);
            return Reply(false, blocked.Reason);
        }

        using var admission = host.BeforeChannelWork(plan.ToLaunch.Select(p => p.Channel));
        plan = ChannelAdmission.Filter(plan, admission);
        if (admission.Blocked && plan.ToLaunch.Count == 0 && plan.LocalTasks.Count == 0)
            return Reply(false, CodexObservationGuard.BusyReason);
        var notice = admission.Blocked ? "已跳过控制权不可用的通道。" : "";
        var launched = plan.ToLaunch.Select(p => p.Channel.Id).ToList();
        if (plan.LocalTasks.Count > 0) launched.Add("local");
        var fullQueue = string.IsNullOrWhiteSpace(channelId) && selected.Count == 0;
        if (!host.IsRunning)
        {
            host.StartBatch(plan);
            return Reply(true, (fullQueue ? "已受理日常任务队列。" : "已受理指定任务。") + notice, launched.ToArray());
        }
        if (fullQueue) return Reply(false, "任务队列已在运行中。", launched.ToArray());
        if (plan.ToLaunch.Count != 1 || plan.LocalTasks.Count != 0)
            return Reply(false, "任务队列已在运行中，请先停止或按单个空闲通道启动。");
        var target = plan.ToLaunch[0];
        if (host.IsActive(target.Channel.Id))
            return Reply(false, $"通道「{target.Channel.DisplayName}」已在运行中。", target.Channel.Id);
        if (host.Stopping) return Reply(false, "当前队列正在停止，请稍后再试。");
        if (!host.Append(target)) return Reply(false, "已达到并发上限，或该目标代理正在执行其他通道的任务。", target.Channel.Id);
        return Reply(true, $"已受理通道「{target.Channel.DisplayName}」的追加任务。" + notice, target.Channel.Id);
    }

    private static IEnumerable<TaskConfig> SelectTasks(IReadOnlyList<TaskConfig> queue, string? channelId,
        IReadOnlyList<TaskConfig> selected)
    {
        if (selected.Count == 0)
        {
            if (string.IsNullOrWhiteSpace(channelId)) return queue;
            var scope = TaskScopePlanner.NormalizeId(channelId);
            return queue.Where(t => string.Equals(TaskScopePlanner.NormalizeId(t.ChannelId), scope, StringComparison.OrdinalIgnoreCase));
        }
        var picked = new List<TaskConfig>();
        var scopes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var task in selected)
        {
            var clone = task.Clone();
            clone.Enabled = true;
            picked.Add(clone);
            scopes.Add(TaskScopePlanner.NormalizeId(task.ChannelId));
        }
        foreach (var finish in queue.Where(t => t.IsFinishTask && TaskCompatibilityGuard.IsEffectivelyEnabled(t)
            && scopes.Contains(TaskScopePlanner.NormalizeId(t.ChannelId)))) picked.Add(finish.Clone());
        return picked;
    }
}
