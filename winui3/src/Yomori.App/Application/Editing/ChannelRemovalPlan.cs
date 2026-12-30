using System;
using System.Collections.Generic;
using System.Linq;
using Yomori.Models;

namespace Yomori.UseCases.Editing;

internal sealed record ChannelRemovalPrompt(string ChannelName, IReadOnlyList<string> References,
    int EnabledToday, IReadOnlyList<KeyValuePair<string, string>> Targets);

internal sealed class ChannelRemovalPlan
{
    private sealed record Endpoint(RdpChannel Value, string Id, string Name, string Host, string User,
        int Port, string Bridge, bool Enabled)
    {
        internal static Endpoint Capture(RdpChannel c) => new(c, c.Id, c.DisplayName, c.Host, c.User,
            c.AgentPort, c.BridgePath, c.Enabled);
        internal bool Matches(IReadOnlyList<RdpChannel> channels) =>
            channels.Count(c => Same(c.Id, Id)) == 1 && channels.Any(c => ReferenceEquals(c, Value)) &&
            this == Capture(Value);
    }

    private readonly Endpoint _source;
    private readonly Dictionary<string, Endpoint> _destinations = new(StringComparer.OrdinalIgnoreCase);
    internal CalendarDocument Before { get; }
    internal string SourceId => _source.Id;
    internal ChannelRemovalPrompt Prompt { get; }

    private static bool Same(string a, string b) => string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<(string Display, CalendarSlot Slot)> All(CalendarDocument document)
    {
        foreach (var slot in document.Daily) yield return ("每日", slot);
        foreach (var rule in document.Week.OrderBy(p => p.Key))
            foreach (var slot in rule.Value) yield return ($"每周 {rule.Key}", slot);
        foreach (var rule in document.Days.OrderBy(p => p.Key, StringComparer.Ordinal))
            foreach (var slot in rule.Value) yield return (rule.Key, slot);
    }

    internal static ChannelRemovalPlan? Prepare(RdpChannel source, IReadOnlyList<RdpChannel> channels,
        CalendarDocument calendar, DateOnly today)
    {
        var endpoint = Endpoint.Capture(source);
        return string.IsNullOrWhiteSpace(source.Id) || !endpoint.Matches(channels) ? null :
            new ChannelRemovalPlan(endpoint, channels, calendar.Copy(), today);
    }

    private ChannelRemovalPlan(Endpoint source, IReadOnlyList<RdpChannel> channels, CalendarDocument before, DateOnly today)
    {
        _source = source;
        Before = before;
        var refs = All(before).SelectMany(s => s.Slot.Queues.Where(q => Same(q.ChannelId, source.Id))
            .Select(q => $"{s.Display} / {s.Slot.Time ?? "手动"} / {s.Slot.Id}（{q.Entries.Count} 步）")).ToList();
        refs.AddRange(before.Bindings.Where(b => Same(b.ChannelId, source.Id)).Select(b => $"环境绑定 / {b.TaskId}"));
        var activeToday = before.Resolve(today).SelectMany(s => s.Queues)
            .Where(q => q.Enabled && Same(q.ChannelId, source.Id)).Sum(q => q.Entries.Count(e => e.Enabled && !string.IsNullOrWhiteSpace(e.TaskId)));
        var choices = new List<KeyValuePair<string, string>> {
            new(TaskScopePlanner.KeepOrphan, "保留原通道引用（不派发，不改成本地）") };
        foreach (var g in channels.GroupBy(c => c.Id, StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(g.Key) || Same(g.Key, source.Id) || Same(g.Key, TaskScopePlanner.KeepOrphan) ||
                g.Count() != 1) continue;
            var candidate = g.Single();
            _destinations.Add(candidate.Id, Endpoint.Capture(candidate));
            choices.Add(new(candidate.Id, candidate.DisplayName));
        }
        choices.Add(new(TaskScopePlanner.LocalScopeId, "改派到本地（当前会话）"));
        Prompt = new(source.Name, refs.AsReadOnly(), activeToday, choices.AsReadOnly());
    }

    // Outcome is a detached document. A UI decision never touches preferences, credentials, runs or the store.
    internal bool TryProject(string? target, IReadOnlyList<RdpChannel> channels, long currentRevision,
        out CalendarDocument? candidate, out string reason)
    {
        candidate = null;
        reason = "通道、账户或编排已变化；未删除，请重新确认。";
        if (target is null || currentRevision != Before.Revision || !_source.Matches(channels)) return false;
        if (target == TaskScopePlanner.KeepOrphan) { reason = ""; return true; }
        if (target != TaskScopePlanner.LocalScopeId &&
            (!_destinations.TryGetValue(target, out var destination) || !destination.Matches(channels))) return false;
        var next = Before.Copy();
        foreach (var item in All(next))
        {
            var rows = item.Slot.Queues.Where(q => Same(q.ChannelId, SourceId)).ToList();
            if (rows.Count == 0) continue;
            if (rows.Count != 1 || item.Slot.Queues.Any(q => Same(q.ChannelId, target)))
            {
                reason = $"{item.Display} / {item.Slot.Id} 已有目标队列或重复来源，请先在编排中处理。";
                return false;
            }
            rows[0].ChannelId = target;
        }
        // Host/user identity does not transfer. Never copy old paths to another account.
        next.Bindings.RemoveAll(b => Same(b.ChannelId, SourceId));
        candidate = next;
        reason = "";
        return true;
    }
}
