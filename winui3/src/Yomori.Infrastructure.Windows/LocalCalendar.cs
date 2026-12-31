using System.Globalization;
using Yomori.Domain.Calendar;
using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Scheduling;

namespace Yomori.Backend.Windows;

public sealed partial class LocalCalendar(Workspace workspace, bool allowLocal, WorkspaceAgent? agent) : ICalendar
{
    private readonly Workspace _workspace = workspace;
    private readonly string _directory = workspace.Root;
    private readonly CalendarStore _store = new(Path.Combine(workspace.Root, "daily_orchestration.v2.json"));
    private readonly CalendarScheduler _scheduler = new();
    private bool _running;
    public CalendarDocument Read() => _store.Read();
    public long Revision => Read().Revision;
    public string SaveTask(long revision, string? id, string? name, string? executable)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120 || name.Any(char.IsControl))
            throw new InvalidOperationException("请输入有效的任务名。");
        var library = new TaskLibrarySession(_store);
        if (library.Document.Revision != revision) throw new InvalidOperationException("任务库已改变。");
        if (id == null)
        {
            library.Create(new TaskConfig { Name = name.Trim(), ScriptPath = _workspace.ProgramPath(executable),
                CloseGameOnScriptExit = false, WaitSeconds = 0 });
        }
        else
        {
            library.Select(id);
            library.Draft!.Name = name.Trim();
            if (executable != null) library.Draft.ScriptPath = _workspace.ProgramPath(executable);
        }
        library.Save();
        return library.SelectedId ?? throw new InvalidDataException("任务未保存。");
    }
    public string SaveSlot(long revision, string? slotId, string? taskId, string? time, bool? enabled, string channel)
    {
        var doc = Read();
        if (doc.Revision != revision || !doc.Library.Any(t => t.Id == taskId && !t.Archived))
            throw new InvalidOperationException("任务不存在或修订已改变。");
        if (time != null && !TimeOnly.TryParseExact(time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new InvalidOperationException("时段必须使用 HH:mm。");
        if (channel.Length != 0 && channel != agent?.Channel) throw new InvalidOperationException("未启用此独立通道。");
        var slot = slotId == null ? new CalendarSlot() : doc.Daily.Single(s => s.Id == slotId);
        if (slotId != null && (slot.Queues.Count != 1 || slot.Queues[0].ChannelId != channel || slot.Queues[0].Entries.Count != 1))
            throw new InvalidOperationException("无法用单任务修改覆盖多通道或多任务时段。");
        if (slotId == null)
        {
            slot.Queues.Add(new CalendarQueue { ChannelId = channel, Entries = [new CalendarEntry { WaitSeconds = 0 }] });
            doc.Daily.Add(slot);
        }
        slot.Time = time;
        slot.Queues[0].Entries[0].TaskId = taskId!;
        if (enabled.HasValue) slot.Queues[0].Enabled = enabled.Value;
        Persist(doc, revision);
        return slot.Id;
    }
    public void SetAutomatic(long revision, bool enabled)
    {
        var doc = Read();
        doc.CalendarMode = enabled;
        Persist(doc, revision);
        _running = false;
    }
    private void Persist(CalendarDocument document, long revision)
    {
        if (document.Revision != revision || !_store.Save(document, revision)) throw new InvalidOperationException("日历已改变，请刷新。");
        _scheduler.AdvanceCalendarGeneration(reload: true);
    }
    public Work Claim(string batch, string slot, long revision, bool automatic, DateTimeOffset now)
    {
        var doc = Read();
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        var error = CalendarCoordinator.ValidateCalendarStart(doc, today, slot, revision, automatic, now,
            CalendarExecutionScope.Date, out var selected);
        if (error != null || selected == null) throw new InvalidOperationException(error ?? "时段无效。");
        var queues = selected.Queues.Where(q => q.Enabled).ToList();
        if (queues.Count != 1 || queues[0].Finish != "keep")
            throw new InvalidOperationException("一次只支持一条保留连接的队列。");
        var channel = queues[0].ChannelId;
        if (channel.Length == 0 && !allowLocal) throw new InvalidOperationException("未授权本机运行。");
        string? generation = channel.Length == 0 ? null : agent?.Check(channel)
            ?? throw new InvalidOperationException("独立通道未启用。");
        var steps = new List<Launch>();
        foreach (var entry in queues[0].Entries.Where(x => x.Enabled))
        {
            var item = doc.Library.SingleOrDefault(t => t.Id == entry.TaskId && !t.Archived);
            if (item == null) throw new InvalidOperationException("缺少任务定义。");
            var task = item.Task;
            if (!task.Enabled || !task.IsScriptTask || task.IsLegacyMasTask || task.HasEnabledSubtasks ||
                task.WaitMode != WaitModes.DirectProcess || task.UseArgs || task.EnableWatchdog || task.ExternalLogEnabled ||
                task.PreviewStallEnabled || task.CloseGameOnScriptExit || task.TimeoutMinutes is < 0 or > 10080 ||
                doc.Bindings.Any(b => b.TaskId == item.Id))
                throw new InvalidOperationException("此任务需要尚未接入的执行能力，未启动。");
            var path = _workspace.ApprovedPath(Path.GetFileName(task.ScriptPath));
            if (!string.Equals(task.ScriptPath, path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("脚本不在当前工作区。");
            steps.Add(new(path, task.TimeoutMinutes, entry.WaitSeconds, task.Name));
        }
        if (steps.Count == 0) throw new InvalidOperationException("没有启用的任务。");
        var claims = CalendarSchedule.Claim<CalendarQueue>(queues, today, selected, now, q => q.ChannelId,
            q => q.Entries.Where(e => e.Enabled).Select(e => e.TaskId), _ => channel.Length == 0 ? "本机" : channel,
            pending => CalendarCoordinator.TryClaimMany(_store, pending, revision, automatic));
        if (claims.Claims.Count != 1) throw new InvalidOperationException("本时段已认领或计划已改变。");
        var run = claims.Claims[0].Run;
        if (!CalendarCoordinator.CanContinueClaim(Read(), revision, run.Token, today, slot, channel, batch))
            throw new InvalidDataException("认领已失效。");
        return new(batch, slot, run.Token, steps, channel, generation, generation == null ? null : Guid.NewGuid().ToString("N"));
    }
    public void Bind(Work work)
    {
        if (!_store.NoteBatch(work.Claim, work.Batch, "dispatched")) throw new InvalidDataException("认领绑定失败。");
    }
    public async Task AdvanceAsync(DateTimeOffset now, Action<string, long> due, Action<string> diagnostic)
    {
        var doc = Read();
        var local = DateTime.SpecifyKind(now.LocalDateTime, DateTimeKind.Unspecified);
        var current = new CalendarTimeSnapshot(now, local, TimeZoneInfo.Local.Id, now.Offset);
        if (!_running || !doc.CalendarMode)
        {
            _scheduler.Reset(current);
            _running = doc.CalendarMode;
            return;
        }
        var tick = _scheduler.Advance(current, doc.Resolve);
        if (tick.Kind != CalendarTickKind.Normal)
        {
            _scheduler.AdvanceCalendarGeneration();
            _scheduler.Reset(current);
            diagnostic("本机时钟变化，未自动补跑错过的时段。");
            return;
        }
        if (tick.Missed.Count > 0) diagnostic("已错过日历时段，请检查运行记录。");
        await _scheduler.DrainAsync(a => { a(); return Task.CompletedTask; }, () => true,
            (day, id, currentSlot, token) =>
            {
                if (currentSlot() && !token.IsCancellationRequested && day == current.Day) due(id, doc.Revision);
                return Task.FromResult("");
            }, diagnostic);
    }
}
