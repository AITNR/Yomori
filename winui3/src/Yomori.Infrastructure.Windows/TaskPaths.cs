using Yomori.Contracts;
using Yomori.Models;

namespace Yomori.Backend.Windows;

public sealed partial class LocalCalendar
{
    private static bool SameScope(CalendarBinding binding, string task, string channel) =>
        string.Equals(binding.TaskId, task, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(binding.ChannelId, channel, StringComparison.OrdinalIgnoreCase);

    private static TaskDefinition ScriptDefinition(CalendarDocument doc, string? id) =>
        doc.Library.SingleOrDefault(t => t.Id == id && !t.Archived && t.Task.IsScriptTask && !t.Task.IsLegacyMasTask)
        ?? throw new InvalidOperationException("请选择仍在任务库中的脚本。");

    public TaskPaths Paths(Command command)
    {
        var doc = Read();
        if (command.Channel == null || command.Version != config.Version || command.Revision != doc.Revision)
            throw new InvalidOperationException("通道或任务已改变，请刷新。");
        var id = ScriptDefinition(doc, command.Target).Id;
        var key = config.BindingTarget(command.Channel);
        var rows = doc.Bindings.Where(b => SameScope(b, id, command.Channel)).ToArray();
        if (rows.Length == 0) return new(null, null, false);
        if (rows.Length != 1 || rows[0].TargetKey != key || rows[0].WorkingDirectory != null)
            return new(null, null, true);
        var row = rows[0];
        return new(row.ScriptPath == null ? null : _workspace.ProgramKey(row.ScriptPath),
            row.LogPath == null ? null : _workspace.LogKey(row.LogPath), false);
    }

    private void SetPaths(CalendarDocument before, string? target, string channel, string? program, string? log,
        string? version, bool? confirmed)
    {
        if (version != config.Version || confirmed != true) throw new InvalidOperationException("请重新核对目标和路径。");
        var doc = before.Copy();
        var item = ScriptDefinition(doc, target);
        var key = config.BindingTarget(channel);
        doc.Bindings.RemoveAll(b => SameScope(b, item.Id, channel));
        if (!string.IsNullOrWhiteSpace(program) || !string.IsNullOrWhiteSpace(log))
        {
            doc.Bindings.Add(new CalendarBinding { TaskId = item.Id, ChannelId = channel, TargetKey = key,
                ScriptPath = string.IsNullOrWhiteSpace(program) ? null : _workspace.ProgramPath(program),
                LogPath = string.IsNullOrWhiteSpace(log) ? null : _workspace.LogPath(log) });
        }
        Persist(doc, before.Revision);
    }

    private TaskDefinition ResolvePaths(CalendarDocument doc, TaskDefinition item, string channel)
    {
        var rows = doc.Bindings.Where(b => SameScope(b, item.Id, channel)).ToArray();
        if (rows.Length == 0) return item;
        if (rows.Length != 1 || rows[0].TargetKey != config.BindingTarget(channel) || rows[0].WorkingDirectory != null)
            throw new InvalidOperationException("路径覆盖的目标已变化、存在重复或使用自定义工作目录，请重新确认。");
        var copy = item.Copy();
        if (rows[0].ScriptPath is { } path) copy.Task.ScriptPath = path;
        if (rows[0].LogPath is { } log) copy.Task.ExternalLogPath = log;
        return copy;
    }
}
