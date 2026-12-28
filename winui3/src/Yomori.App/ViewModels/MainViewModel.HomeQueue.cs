using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Editing;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    internal readonly record struct HomeQuickTaskView(Guid Token, string DisplayName, bool Enabled, bool CanToggleEnabled);
    internal readonly record struct HomeCalendarView(int Count, IReadOnlyList<string> Rows);

    // A row identifier is valid only for the most recently displayed snapshot.
    // The live task reference never leaves the business boundary.
    private readonly Dictionary<Guid, TaskConfig> _homeQuickTargets = new();

    internal IReadOnlyList<HomeQuickTaskView> CaptureHomeQuickTasks()
    {
        _homeQuickTargets.Clear();
        var tasks = ScopeTasks.Where(task => !task.IsFinishTask).ToList();
        if (tasks.Count == 0) tasks = Config.Tasks.Where(task => !task.IsFinishTask).ToList();
        var result = new List<HomeQuickTaskView>(tasks.Count);
        foreach (var task in tasks)
        {
            var token = Guid.NewGuid();
            var editable = task.CanToggleEnabled && Tasks.Contains(task);
            if (editable) _homeQuickTargets.Add(token, task);
            result.Add(new(token, task.DisplayName, task.Enabled, editable));
        }
        return result;
    }

    internal void ReleaseHomeQuickTasks() => _homeQuickTargets.Clear();

    internal bool SetHomeQuickTaskEnabled(Guid token, bool expected, bool desired, string correlation)
    {
        if (IsRunning || CalendarModeActive || !_homeQuickTargets.TryGetValue(token, out var task) ||
            !Tasks.Contains(task) || !task.CanToggleEnabled || task.Enabled != expected) return false;
        if (task.Enabled == desired) return true;
        return TaskToggleApplier.Apply([new TaskToggleChange(task, desired, expected)], correlation).Succeeded;
    }

    internal HomeCalendarView CaptureHomeCalendar()
    {
        ReleaseHomeQuickTasks();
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
