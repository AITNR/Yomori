using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Editing;

namespace Yomori.ViewModels;


internal readonly record struct HomeCalendarView(int Count, IReadOnlyList<string> Rows);

public sealed partial class MainViewModel
{

    internal HomeCalendarView CaptureHomeCalendar()
    {
        var doc = CalendarPlans.Read();
        var today = DailyCalendar.Today(DateTimeOffset.Now, TimeZoneInfo.Local);
        var rows = new List<string>();
        var count = 0;
        foreach (var slot in doc.Resolve(today))
        {
            foreach (var queue in slot.Queues.Where(q => q.Enabled))
            {
                var channel = queue.ChannelId.Length == 0 ? "本地执行" :
                    Config.Rdp.Channels.FirstOrDefault(x => x.Id == queue.ChannelId)?.DisplayName ?? "通道已移除";
                var tasks = queue.Entries.Where(e => e.Enabled && e.TaskId.Length != 0)
                    .Select(e => doc.Library.FirstOrDefault(t => t.Id == e.TaskId && !t.Archived))
                    .Where(t => t != null).Select(t => t!.Task.DisplayName).ToArray();
                if (tasks.Length == 0) continue;
                count += tasks.Length;
                rows.Add($"{slot.Time ?? "手动"} · {channel}　{string.Join(" → ", tasks)}");
            }
        }
        return new(count, rows);
    }
}
