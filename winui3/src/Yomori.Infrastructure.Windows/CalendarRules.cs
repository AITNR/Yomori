using System.Globalization;
using Yomori.Models;

namespace Yomori.Backend.Windows;

public sealed partial class LocalCalendar
{
    // Missing and empty have different meanings. Only an explicit reset removes a rule.
    public static List<CalendarSlot>? Rule(CalendarDocument doc, string? scope, bool create = false, bool reset = false)
    {
        if (scope is null or "daily")
        {
            if (reset) throw new InvalidOperationException("每日安排没有可继承的上层规则。");
            return doc.Daily;
        }
        if (scope.Length == 6 && scope.StartsWith("week-", StringComparison.Ordinal) && scope[5] is >= '0' and <= '6')
            return Lookup(doc.Week, scope[5] - '0');
        if (DateOnly.TryParseExact(scope, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            return Lookup(doc.Days, scope);
        throw new InvalidOperationException("规则须为 daily、week-0 至 week-6 或 yyyy-MM-dd。");

        List<CalendarSlot>? Lookup<T>(Dictionary<T, List<CalendarSlot>> rules, T key) where T : notnull
        {
            if (reset) return rules.Remove(key, out var old) ? old : throw new InvalidOperationException("该规则已在沿用上层安排。");
            if (rules.TryGetValue(key, out var slots)) return slots;
            if (!create) return null;
            return rules[key] = [];
        }
    }
    // Offline planning is allowed for a configured queue. Argument grants and dispatch
    // still require the original listener and runtime target checks.
    private void CheckPlanChannel(string id)
    {
        config.CheckCurrent();
        if (!config.IsConfiguredChannel(id)) CheckChannel(id);
    }
    private void CheckChannel(string id)
    {
        if (id.Length == 0) return;
        if (_agents == null) throw new InvalidOperationException("请先启用指定的独立通道。");
        _agents.Require(id);
    }
    private static CalendarSlot RequireSlot(List<CalendarSlot> slots, string? target) =>
        slots.SingleOrDefault(s => s.Id == target) ?? throw new InvalidOperationException("此规则中找不到选中的时段。");

    private void ChangeRule(CalendarDocument before, string? scope, string method, string? target,
        string? task, string channel, string? fromChannel, int? index, int? destination, bool? enabled, int? seconds,
        Func<bool>? stillCurrent = null)
    {
        var doc = before.Copy();
        if (method == "reset-rule") Rule(doc, scope, reset: true);
        else if (method == "rest-day")
        {
            if (scope is null or "daily" || enabled != true) throw new InvalidOperationException("请确认要清空的每周或指定日期规则。");
            Rule(doc, scope, create: true)!.Clear();
        }
        else
        {
            var slots = Rule(doc, scope) ?? throw new InvalidOperationException("该规则尚未设置。");
            var slot = RequireSlot(slots, target);
            if (method == "delete-slot") slots.Remove(slot);
            else if (method == "toggle-queue")
            {
                var queue = slot.Queues.SingleOrDefault(q => q.ChannelId == channel)
                    ?? throw new InvalidOperationException("通道队列已改变。");
                queue.Enabled = enabled ?? throw new InvalidOperationException("请指定队列启用状态。");
            }
            else
            {
                CalendarEntry entry;
                if (method == "append-wait")
                {
                    if (seconds is not (>= 1 and <= 3600)) throw new InvalidOperationException("等待时长须为 1 至 3600 秒。");
                    entry = new CalendarEntry { WaitSeconds = seconds.Value,
                        WaitTiming = enabled == true ? WaitTimings.BeforeConnect : WaitTimings.AfterConnect };
                }
                else if (method == "append-entry")
                {
                    if (!doc.Library.Any(t => t.Id == task && !t.Archived)) throw new InvalidOperationException("任务已移除。");
                    entry = new CalendarEntry { TaskId = task!, WaitSeconds = 0 };
                }
                else
                {
                    var source = slot.Queues.SingleOrDefault(q => q.ChannelId == fromChannel);
                    if (source == null || index is not int position || position < 0 || position >= source.Entries.Count ||
                        source.Entries[position].TaskId != task) throw new InvalidOperationException("原通道、任务或顺序已改变。");
                    entry = source.Entries[position];
                    if (method == "edit-wait")
                    {
                        if (entry.TaskId.Length != 0 || channel != fromChannel || seconds is not (>= 1 and <= 3600))
                            throw new InvalidOperationException("请选择原通道的等待项，填写 1 至 3600 秒。");
                        var timing = enabled switch { true => WaitTimings.BeforeConnect, false => WaitTimings.AfterConnect, null => entry.WaitTiming };
                        if (entry.WaitSeconds == seconds.Value && timing == entry.WaitTiming) throw new InvalidOperationException("等待设置没有改变。");
                        entry.WaitTiming = timing;
                        if (CalendarEntryRules.InvalidBeforeConnectWaitCount(source.Entries) != 0)
                            throw new InvalidOperationException("连接前等待只能放在第一条启用的步骤。");
                        entry.WaitSeconds = seconds.Value;
                        Persist(doc, before.Revision);
                        return;
                    }
                    if (method == "toggle-entry")
                    {
                        if (enabled == null || !CalendarEntryRules.CanSetEnabled(source.Entries, position, enabled.Value))
                            throw new InvalidOperationException("请核对连接前等待的位置。");
                        entry.Enabled = enabled.Value;
                        Persist(doc, before.Revision, stillCurrent);
                        return;
                    }
                    source.Entries.RemoveAt(position);
                    if (source.Entries.Count == 0 && (method == "remove-entry" || fromChannel != channel)) slot.Queues.Remove(source);
                }
                if (method != "remove-entry")
                {
                    CheckPlanChannel(channel);
                    var queue = slot.Queues.SingleOrDefault(q => q.ChannelId == channel);
                    if (queue == null) slot.Queues.Add(queue = new CalendarQueue { ChannelId = channel });
                    int insert = destination ?? queue.Entries.Count;
                    if (insert < 0 || insert > queue.Entries.Count) throw new InvalidOperationException("目标位置不在队列内。");
                    queue.Entries.Insert(insert, entry);
                }
                if (slot.Queues.Any(q => CalendarEntryRules.InvalidBeforeConnectWaitCount(q.Entries) != 0))
                    throw new InvalidOperationException("连接前等待只能出现在队列首项。");
                if (slot.Queues.Count == 0) throw new InvalidOperationException("这是最后一个任务，请删除整个时段。");
            }
        }
        Persist(doc, before.Revision, stillCurrent);
    }
}
