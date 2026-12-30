using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    internal static async Task CheckCalendarTaskRpcAsync()
    {
        var fixture = new YomoriMcpServer();
        try { await fixture.ExerciseCalendarTaskRpcAsync(); }
        finally
        {
            fixture._listenerCts.Dispose();
            Directory.Delete(fixture.PackageRoot, true);
        }
    }

    private async Task ExerciseCalendarTaskRpcAsync()
    {
        _vm.CalendarPlans = new(Path.Combine(PackageRoot, "calendar.json"));
        var seed = new CalendarDocument
        {
            Daily = [new CalendarSlot { Id = "slot", Queues = [
                new CalendarQueue { ChannelId = "alpha", Entries = [
                    new CalendarEntry { TaskId = "x" }, new CalendarEntry { TaskId = "x" }] },
                new CalendarQueue { ChannelId = "beta", Entries = [new CalendarEntry { TaskId = "x" }] }
            ]}],
            Library = [new TaskDefinition { Id = "x", Task = new TaskConfig { Name = "x" } }],
        };
        Check(_vm.CalendarPlans.Save(seed, 0), "MCP fixture seed");
        var day = DailyCalendar.Today(DateTimeOffset.Now, TimeZoneInfo.Local).ToString("yyyy-MM-dd");
        var request = new ToolArgs { Day = day, Rule = "daily", Action = "start", SlotId = "slot",
            Revision = seed.Revision, ChannelId = "alpha", StepIndices = [1] };
        async Task<JsonElement> Call(ToolArgs a, CancellationToken? token = null) =>
            JsonSerializer.SerializeToElement(await CalendarTasksAsync(a, token ?? _listenerCts.Token));
        async Task Reject(ToolArgs a) => Check((await Call(a)).TryGetProperty("isError", out _), "不精确的 MCP 操作须拒绝");
        _access = new(null);
        await Reject(request);
        _access = new("fixture-only");
        await Reject(request with { Task = "name" });
        await Reject(request with { Revision = seed.Revision + 1 });
        await Reject(request with { ChannelId = null });
        await Reject(request with { AllChannels = true });
        await Reject(request with { SlotId = "missing" });
        await Reject(request with { StepIndices = [1, 0] });
        await Reject(request with { Rule = "weekly", Action = "disable" });
        using var remoteListener = new CancellationTokenSource();
        Check((await Call(request, remoteListener.Token)).TryGetProperty("isError", out _), "拒绝另一 listener");
        Check(_calendarStarts == 0, "拒绝请求不执行");
        await Reject(request); // simulated host did not admit any work
        Check(_calendarStarts == 1 && _lastCalendarSteps!.SequenceEqual(new[] {1}), "只提交选中的步骤");
        _calendarAdmission = new("待回执", [], ["alpha"]);
        JsonElement admission = (await Call(request)).GetProperty("structuredContent");
        Check(admission.GetProperty("status").GetString() == "check_receipts"
            && admission.GetProperty("accepted_channels").GetArrayLength() == 0, "不能将不确定回执报告为成功");
        _calendarAdmission = new("已接纳", ["alpha"], []);
        admission = (await Call(request)).GetProperty("structuredContent");
        Check(admission.GetProperty("status").GetString() == "accepted"
            && admission.GetProperty("accepted_channels")[0].GetString() == "alpha", "仅报告实际接纳");
        _vm.CanEditScripts = false;
        await Reject(request with { Action = "disable" });
        _vm.CanEditScripts = true;
        Check((await Call(request with { Action = "disable" })).TryGetProperty("structuredContent", out _), "关闭确切步骤");
        var after = _vm.CalendarPlans.Read();
        Check(after.Daily[0].Queues[0].Entries[0].Enabled && !after.Daily[0].Queues[0].Entries[1].Enabled &&
            after.Daily[0].Queues[1].Entries[0].Enabled, "不扩大到同定义其他位置或其他通道");
        await Reject(request with { Action = "enable" }); // revision now stale
    }
}
