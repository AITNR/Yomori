using System;
using System.Globalization;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    private async Task<object> CalendarTasksAsync(ToolArgs args, CancellationToken listener)
    {
        var action = args.Action ?? "list";
        if (args.Task is not null || args.Tasks is not null || args.Channel is not null ||
            args.View is not null || args.Cursor is not null || args.Limit is not null)
            return Err("LEGACY_QUEUE_RETIRED：请按新版 rule、slot_id、channel_id、step_indices 查询或选择，不按名称推断。");
        var scope = args.Rule switch
        {
            "date" => CalendarExecutionScope.Date,
            "weekly" => CalendarExecutionScope.Weekly,
            "daily" => CalendarExecutionScope.Daily,
            _ => (CalendarExecutionScope?)null,
        };
        if (scope is null) return Err("请指定 rule=date、weekly 或 daily；不会自动回退旧队列。");
        if (!DateOnly.TryParseExact(args.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var day))
            return Err("day 必须是 yyyy-MM-dd。");
        if (action == "start" && day != DailyCalendar.Today(DateTimeOffset.Now, TimeZoneInfo.Local)) return Err("只能启动今天的安排。");
        if ((action is "start" or "enable" or "disable") && !_access.TokenRequired) return Err("MCP_CALENDAR_WRITE_REQUIRES_TOKEN");
        if (action is not ("list" or "preview" or "start" or "enable" or "disable")) return Err("LEGACY_QUEUE_RETIRED");
        // No fire-and-forget: marshal acceptance to the UI owner and await real preflight/dispatch.
        return await (await OnUiAsync<Task<object>>(() =>
        {
            if (!SkyListenerCurrent(listener)) return Task.FromResult(Err("MCP 已关闭"));
            var doc = _calendar.Read();
            var slots = doc.ResolveForExecution(day, scope.Value);
            if (action == "list")
            {
                if (args.SlotId is not null || args.StepIndices is not null || args.AllChannels.HasValue)
                    return Task.FromResult(Err("list 不执行步骤；请改用 preview。"));
                return Task.FromResult(Ok(new { revision = doc.Revision, day, rule = args.Rule,
                    slots = slots.Select(s => new { slot_id = s.Id, time = s.Time,
                        queues = s.Queues.Where(q => args.ChannelId == null || string.Equals(q.ChannelId, args.ChannelId, StringComparison.OrdinalIgnoreCase))
                        .Select(q => new { channel_id = q.ChannelId, q.Enabled, q.Finish, steps = q.Entries.Select((e, i) =>
                            new { index = i, task_id = e.TaskId, e.Enabled, e.WaitSeconds, e.WaitTiming }) }) }) }));
            }
            if (args.Revision is not long revision || doc.Revision != revision || string.IsNullOrWhiteSpace(args.SlotId))
                return Task.FromResult(Err("时段或修订号缺失或已变化；请重新 list。"));
            if ((args.ChannelId is not null) == (args.AllChannels == true))
                return Task.FromResult(Err("请显式选一个 channel_id（本地为空字符串）或 all_channels=true，不能同时指定。"));
            var matches = slots.Where(s => s.Id == args.SlotId).ToList();
            if (matches.Count != 1) return Task.FromResult(Err("时段不存在或不唯一。"));
            if (args.ChannelId is not null && matches[0].Queues.Count(q => string.Equals(q.ChannelId, args.ChannelId, StringComparison.OrdinalIgnoreCase)) != 1)
                return Task.FromResult(Err("通道不存在或不唯一。"));
            if (action is "enable" or "disable")
            {
                if (args.ChannelId is null || args.StepIndices is not { Length: 1 } indices)
                    return Task.FromResult(Err("修改必须指定一个通道和一个确切的步骤位置。"));
                if (!_calendar.Editable || !SkyListenerCurrent(listener)) return Task.FromResult(Err("运行、占用或草稿状态不允许写入。"));
                var actual = scope.Value switch
                {
                    CalendarExecutionScope.Date => doc.Days.GetValueOrDefault(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                    CalendarExecutionScope.Weekly => doc.Week.GetValueOrDefault(((int)day.DayOfWeek + 6) % 7),
                    _ => doc.Daily,
                };
                if (actual is null) return Task.FromResult(Err("此规则是继承结果，未修改父规则；请选择实际规则。"));
                var slot = actual.Single(s => s.Id == args.SlotId);
                var queue = slot.Queues.Single(q => string.Equals(q.ChannelId, args.ChannelId, StringComparison.OrdinalIgnoreCase));
                var index = indices[0];
                var enabled = action == "enable";
                if (!CalendarEntryRules.CanSetEnabled(queue.Entries, index, enabled))
                    return Task.FromResult(Err("步骤不存在或将使连接前等待无效，未保存。"));
                if (queue.Entries[index].Enabled != enabled)
                {
                    queue.Entries[index].Enabled = enabled;
                    if (!_calendar.Editable || !SkyListenerCurrent(listener) || !_calendar.Save(doc, revision))
                        return Task.FromResult(Err("状态或修订号已变化，未保存。"));
                }
                return Task.FromResult(Ok(new { revision = doc.Revision, slot_id = slot.Id, channel_id = queue.ChannelId, index, enabled }));
            }
            var error = CalendarStepSelection.Select(matches[0], args.ChannelId, args.StepIndices, out var selected);
            if (error is not null) return Task.FromResult(Err(error));
            if (action == "preview")
                return Task.FromResult(Ok(new { revision, message = _calendar.Preview(doc, selected, day, args.ChannelId),
                    queues = selected.Queues.Where(q => args.ChannelId == null || string.Equals(q.ChannelId, args.ChannelId, StringComparison.OrdinalIgnoreCase))
                    .Select(q => new { channel_id = q.ChannelId, q.Finish, q.Entries }) }));
            return Apply();
            async Task<object> Apply()
            {
                if (!SkyListenerCurrent(listener)) return Err("MCP 已关闭");
                var admission = await _calendar.Start(day, args.SlotId, revision, args.ChannelId, scope.Value, args.StepIndices, listener);
                if (admission.Accepted.Length == 0 && admission.Unconfirmed.Length == 0) return Err(admission.Message);
                return Ok(new { status = admission.Unconfirmed.Length != 0 ? "check_receipts" : "accepted",
                    message = admission.Message, accepted_channels = admission.Accepted, unconfirmed_channels = admission.Unconfirmed,
                    day, slot_id = args.SlotId, revision });
            }
        }).ConfigureAwait(false)).ConfigureAwait(false);
    }
}
