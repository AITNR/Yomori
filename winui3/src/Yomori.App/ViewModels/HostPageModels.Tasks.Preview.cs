using Yomori.Contracts;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

internal sealed partial class HostPageModels
{
    private sealed record TaskPreview(TaskBasis Basis, string Day, string Slot, string? Channel);
    private TaskPreview? _taskPreview;

    IReadOnlyList<CalendarPageChannel> ICalendarPage.CaptureCalendarPageChannels() =>
        Current?.Profile?.Channels.Select(c => new CalendarPageChannel(c.Id, c.Name)).ToArray() ?? [];

    private ProfileChannel? TaskChannel(string id) => Current?.Profile?.Channels.FirstOrDefault(c =>
        string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
    private string TaskChannelName(string id) => id.Length == 0 ? "本机" : TaskChannel(id)?.Name ?? "通道不可用";
    private string TaskChannelTarget(string id)
    {
        if (!TaskOnline) return "";
        if (id.Length == 0) return "本机/" + RdpChannelPaths.Slug(Environment.UserName);
        if (TaskChannel(id) is not { Host: { } host, Account: { Length: > 0 } user }) return "";
        var server = RdpTargets.Normalize(host);
        return (RdpTargets.IsLocal(server) ? "本机" : server) + "/" + RdpChannelPaths.Slug(user);
    }
    string ICalendarPage.CalendarTargetKey(string channelId) => TaskChannelTarget(channelId);
    private string? TaskProblem(CalendarDocument doc, string id, string channel, TaskConfig task)
    {
        if (!TaskOnline) return "后台尚未连接";
        if (channel.Length == 0 ? Current?.Profile?.Local != true : TaskChannel(channel)?.Enabled != true)
            return "通道未启用或已被移除";
        if (task.IsLegacyMasTask) return "该旧任务需要重新配置";
        var bindings = doc.Bindings.Where(b => string.Equals(b.TaskId, id, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(b.ChannelId, channel, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (bindings.Length > 1 || bindings.Length == 1 && bindings[0].TargetKey != TaskChannelTarget(channel))
            return "路径绑定与通道目标不符";
        return string.IsNullOrWhiteSpace(bindings.FirstOrDefault()?.ScriptPath ?? task.ScriptPath) ? "尚未配置脚本路径" : null;
    }
    string? ICalendarPage.CalendarTaskBlockedReason(CalendarDocument doc, string taskId, string channelId, TaskConfig task) =>
        TaskProblem(doc, taskId, channelId, task);

    // The synchronous projection is only for displaying drafts and choosing a candidate for preflight.
    private CalendarSlotPreview TaskDisplay(CalendarDocument doc, CalendarSlot slot, string? channel)
    {
        var blocked = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lines = new List<string>();
        int ready = 0;
        foreach (var queue in slot.Queues.Where(q => channel == null || q.ChannelId == channel))
        {
            var id = queue.ChannelId;
            var reason = queue.Enabled ? null : "通道已关闭";
            int count = 0;
            foreach (var entry in queue.Entries.Where(e => e.Enabled && e.TaskId.Length != 0))
            {
                var item = doc.Library.FirstOrDefault(d => string.Equals(d.Id, entry.TaskId, StringComparison.OrdinalIgnoreCase));
                if (item == null) { reason ??= "缺少任务定义"; break; }
                if (item.Archived) continue;
                ++count;
                reason ??= TaskProblem(doc, item.Id, id, item.Task);
            }
            if (count == 0) reason ??= "没有已启用的任务";
            if (reason != null) blocked[id] = reason;
            else ++ready;
            lines.Add(TaskChannelName(id) + " · " + (reason ?? $"{count} 个任务，启动前由后台预检"));
        }
        return new(ready, lines.Count == 0 ? "没有可用的队列。" : string.Join(Environment.NewLine, lines), blocked);
    }
    string ICalendarPage.PreviewCalendarSlot(CalendarDocument doc, CalendarSlot slot, string? channelId) =>
        TaskDisplay(doc, slot, channelId).Message;
    CalendarSlotPreview ICalendarPage.PreviewCalendarSlotDetail(CalendarDocument doc, CalendarSlot slot, string? channelId) =>
        TaskDisplay(doc, slot, channelId);
    CalendarSlotPreview ICalendarPage.PreviewCalendarSlotStart(CalendarDocument doc, CalendarSlot slot, DateOnly day,
        ChannelLaunchPolicy policy, string? channelId) => Current?.TodayKey != DailyCalendar.Key(day) || doc.Revision != Current?.Revision
        ? new(0, "日期或修订已变化，请刷新。", new Dictionary<string, string>()) : TaskDisplay(doc, slot, channelId);

    async Task<CalendarSlotPreview> ICalendarPage.CheckCalendarSlotAsync(CalendarDocument doc, CalendarSlot slot, DateOnly day, string? channelId)
    {
        _taskPreview = null;
        var basis = TaskCheck(doc.Revision);
        var key = DailyCalendar.Key(day);
        if (key != Current?.TodayKey) throw TaskConflict();
        var reply = CheckTaskReply(await _session.QueryAsync(new("preflight", Revision: basis.Revision, Target: slot.Id,
            Channel: channelId, Scope: key, Version: basis.Version)));
        if (reply.Position.Epoch != basis.Epoch || TaskCheck(doc.Revision) != basis || key != Current?.TodayKey ||
            reply.Checks is not { Length: > 0 } checks || checks.Any(r => channelId != null && r.Channel != channelId ||
                !slot.Queues.Any(q => q.Enabled && q.ChannelId == r.Channel))) throw TaskConflict();
        var blocked = checks.Where(r => r.Problem != null).ToDictionary(r => r.Channel, r => r.Problem!, StringComparer.OrdinalIgnoreCase);
        var lines = checks.Select(r =>
        {
            var finish = slot.Queues.Single(q => q.ChannelId == r.Channel).Finish switch
            { "disconnect" => "，完成后断开连接", "logoff" => "，完成后注销账户", _ => "" };
            return TaskChannelName(r.Channel) + " · " + (r.Problem ?? $"{r.Steps} 步{finish}");
        });
        if (blocked.Count == 0) _taskPreview = new(basis, key, slot.Id, channelId);
        return new(blocked.Count == 0 ? checks.Length : 0, string.Join(Environment.NewLine, lines), blocked);
    }

    async Task<string> ICalendarPage.StartCalendarSlotAsync(DateOnly day, string slotId, long expectedRevision, string? channelId)
    {
        var basis = TaskCheck(expectedRevision);
        var key = DailyCalendar.Key(day);
        if (_taskPreview != new TaskPreview(basis, key, slotId, channelId) || key != Current?.TodayKey || _session.HasDrafts)
            throw TaskConflict();
        _taskPreview = null;
        var reply = CheckTaskReply(await _session.SendForEpochAsync(new("start", Guid.NewGuid(), basis.Revision, slotId,
            Channel: channelId, Scope: key, Version: basis.Version), basis.Epoch));
        if (reply.Run is not { } run) throw new InvalidOperationException("未收到批次回执，请核对后台状态。");
        return $"批次 {run.Batch} · {run.State}";
    }
}
