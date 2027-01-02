using System.IO;
using Yomori.Contracts;

namespace Yomori.ViewModels;

internal enum TaskPolicyAction { Wait, Watchdog, Picture, Game, Stall }
internal sealed record TaskPolicySelection(string Id, long Version, long Revision, TaskPolicyAction Action, string? Channel);
internal sealed record TaskPolicyChoice(string? Mode = null, string? Target = null, int? Seconds = null);
internal sealed record TaskPolicyPreview(string Script, string? Destination, string[] Programs);
internal sealed record TaskPolicyBinding(string Script, string? Destination, string? Generation, Guid Instance, Guid Observation);

internal static class TaskPolicyFlow
{
    internal static bool Legacy(TaskInfo task) => task.LegacyOk || task.LegacyProcesses > 0 || task.LegacyWindows > 0;

    internal static bool ProgramName(string name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 180 &&
        name == name.Trim() && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
        name.IndexOfAny(['/', '\\', ':', ';', ',', '，', '；', '|']) < 0 && !name.Any(char.IsControl) && Path.GetFileName(name) == name;

    // Capture only stable execution identity. Frame counters may advance while the prompt is open.
    internal static TaskPolicyBinding Bind(Snapshot view, TaskInfo task, TaskPolicySelection selection, TaskPaths paths)
    {
        var stall = selection.Action == TaskPolicyAction.Stall;
        var channel = selection.Channel;
        if (selection.Action is not (TaskPolicyAction.Stall or TaskPolicyAction.Game) || channel == null || paths.Changed ||
            view.Maintenance || view.Active != null || view.Unresolved != null || view.Position.Epoch == Guid.Empty ||
            selection.Id != task.Id || view.Tasks.Count(t => t.Id == task.Id && t.Version == task.Version) != 1 ||
            view.Profile?.Policy is not { WizardPending: false, Pending: 0, Mcp: not "write" } policy ||
            task.WaitMode != "direct_process" || Legacy(task) || task.LegacyWatchdog || !task.Enabled ||
            string.IsNullOrWhiteSpace(paths.Program ?? task.Executable))
            throw new InvalidOperationException("请先完成引导，停用外部写入，核对脚本路径，移除旧监控并选择等待脚本退出。");
        var script = (paths.Program ?? task.Executable)!;
        if (stall && (task.CloseGameOnScriptExit || task.Children?.Any(c => c.Enabled && c.Kind == "gui_click") == true) ||
            !stall && task.PictureEnabled && task.PictureForceStop)
            throw new InvalidOperationException("静止强停不能与退出清理或启用的界面回放同时使用。请先移除冲突设置。");
        if (channel.Length == 0)
        {
            if (stall || !view.CanRunLocal || !view.Profile.Local) throw new InvalidOperationException("请核对本机执行权限。静止强停仅支持远程通道。");
            return new(script, "本机", null, default, default);
        }
        if (!policy.AgentEnabled || view.Profile.Channels.SingleOrDefault(c => c.Id == channel) is not { Enabled: true } ||
            view.Agents?.SingleOrDefault(a => a.Channel == channel) is not { Online: true, Readiness: "ready",
                CleanupGeneration.Length: > 0, CleanupTarget.Length: > 0 } agent)
            throw new InvalidOperationException("请启用该通道并连接支持进程清理的独立会话代理，等待就绪后再核对。");
        if (!stall) return new(script, agent.CleanupTarget, agent.CleanupGeneration, default, default);
        var surfaces = view.Surfaces?.Where(s => s.Channel == channel && s.Mode == "embedded" && s.BackgroundPicture).ToArray();
        if (surfaces is not [{ PictureFresh: true, Error: null, State: "presenting" or "connected" } surface] ||
            surface.Instance == Guid.Empty || surface.Observation == Guid.Empty)
            throw new InvalidOperationException("请连接该通道的 FreeRDP AVC444 画面，开启后台静止提醒并等待新样本。");
        return new(script, agent.CleanupTarget, agent.CleanupGeneration, surface.Instance, surface.Observation);
    }

    internal static Command Build(TaskInfo task, TaskPolicySelection selection, string profile, TaskPolicyChoice choice,
        TaskPolicyBinding? binding, string[] programs)
    {
        var channel = selection.Channel;
        if (task.Id != selection.Id || task.Version != selection.Version || string.IsNullOrWhiteSpace(profile) ||
            selection.Revision < 0 || binding != null && (task.WaitMode != "direct_process" ||
                string.IsNullOrWhiteSpace(binding.Script) || (channel == "" ? binding.Generation != null : string.IsNullOrEmpty(binding.Generation))) ||
            (selection.Action is TaskPolicyAction.Stall or TaskPolicyAction.Game) != (channel != null) ||
            (binding != null) != (channel != null))
            throw new InvalidOperationException("请重新选择任务和执行环境。");
        var operation = Guid.NewGuid();
        Command Change(string method, string? name, bool enabled, string? target = null, int? seconds = null) =>
            new(method, operation, selection.Revision, task.Id, name, Executable: target, Enabled: enabled,
                Channel: channel, Version: profile, Seconds: seconds, CleanupGeneration: binding?.Generation,
                Instance: binding?.Instance ?? default, Binding: binding?.Observation ?? default);
        var value = choice.Target;
        bool Listed() => value != null && ProgramName(value) && programs.Contains(value, StringComparer.Ordinal);
        switch (selection.Action)
        {
            case TaskPolicyAction.Watchdog when task.LegacyWatchdog:
                return Change("remove-watchdog", "confirm-remove", false);
            case TaskPolicyAction.Picture:
                if (choice.Seconds != null && (choice.Seconds is < 60 or > 3600 || task.WaitMode == "fire_and_continue")) break;
                return Change("task-picture", task.PictureForceStop ? "replace-force-stop" : null, choice.Seconds != null, seconds: choice.Seconds);
            case TaskPolicyAction.Game when binding != null && Listed() &&
                !string.Equals(value, binding.Script, StringComparison.OrdinalIgnoreCase):
                return Change("task-game", "confirm-owned-game", true, value);
            case TaskPolicyAction.Stall when binding != null && binding.Instance != Guid.Empty && binding.Observation != Guid.Empty &&
                !string.IsNullOrEmpty(binding.Generation) && !string.IsNullOrEmpty(channel) && choice.Seconds is >= 60 and <= 3600:
                return Change("task-stall", "confirm-task-stall", true, seconds: choice.Seconds);
            case TaskPolicyAction.Wait:
                var mode = choice.Mode;
                var convert = Legacy(task);
                var keep = mode == "direct_process" && task.CloseGameOnScriptExit;
                if (mode != "direct_process" && task.Children?.Any(c => c.Enabled) == true)
                    throw new InvalidOperationException("请先停用子任务，再选择其他等待方式。");
                if (mode switch
                {
                    "direct_process" => value != null,
                    "fire_and_continue" => convert || value != null,
                    "process_name" => !Listed(),
                    "window_title" or "cmdline_keyword" => string.IsNullOrWhiteSpace(value) || value.Length > 100 || value.Any(char.IsControl),
                    _ => true
                }) break;
                var method = convert ? (keep ? "replace-monitor-keep" : "replace-monitor") : (keep ? "wait-keep-game" : "wait-mode");
                return Change(method, mode, true, value?.Trim());
        }
        throw new InvalidOperationException("请核对等待方式、目标程序或静止秒数。未提交修改。");
    }
}
