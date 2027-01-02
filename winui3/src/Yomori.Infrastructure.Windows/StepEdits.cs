using Yomori.Models;
using Yomori.Services;

namespace Yomori.Backend.Windows;

public sealed partial class LocalCalendar
{
    private static bool LegacyMonitor(TaskConfig task) => task.ProcessKeywords.Count != 0 || task.WindowKeywords.Count != 0 ||
        task.WindowProcessKeyword != null;
    private static string MonitorKeyword(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 100 || value.Any(char.IsControl))
            throw new InvalidOperationException("请填写 1 至 100 个字符的监控关键词，不允许控制字符。");
        return value.Trim();
    }
    private void EditStep(long revision, string method, string? task, string? child, string? name, string? executable,
        int? seconds, bool? enabled, int? destination, Yomori.Contracts.LogSettings? logOptions)
    {
        var library = new TaskLibrarySession(_store);
        if (library.Document.Revision != revision) throw new InvalidOperationException("任务库已改变。");
        library.Select(task ?? "");
        var parent = library.Draft!;
        if (!parent.IsScriptTask || parent.IsLegacyMasTask) throw new InvalidOperationException("请先选择可编辑的脚本。");
        var items = parent.Subtasks;
        if (method == "arguments")
        {
            var args = NormalizeArguments(name);
            if (child == null) { parent.Args = args; parent.UseArgs = args.Length > 0; }
            else
            {
                var target = items.SingleOrDefault(x => x.Id == child && x.Kind == SubtaskConfig.ScriptKind)
                    ?? throw new InvalidOperationException("脚本子任务已改变。");
                target.Args = args;
            }
        }
        else if (method == "save-replay")
        {
            if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl) || seconds is not (>= 0 and <= 3600) ||
                enabled == null || destination is not (0 or 1 or 2)) throw new InvalidOperationException("请核对回放方式、名称和延时。");
            var replay = child == null ? new SubtaskConfig() : items.SingleOrDefault(s => s.Id == child && s.Kind == SubtaskConfig.GuiClickKind)
                ?? throw new InvalidOperationException("原回放子任务已改变。");
            replay.Name = name.Trim();
            replay.Enabled = enabled.Value;
            replay.DelaySeconds = seconds.Value;
            replay.Locator = destination switch { 0 => "annotated", 1 => "template", _ => "uia" };
            replay.ProfilePath = Workspace.ReplayLeaf(executable, ".json");
            if (child == null) items.Add(replay);
        }
        else if (method == "task-log")
        {
            if (enabled == null) throw new InvalidOperationException("请选择是否读取日志。");
            parent.ExternalLogPath = enabled.Value ? _workspace.LogPath(name) : "";
            parent.ExternalLogEnabled = enabled.Value;
            parent.ExternalLogRecursive = false;
            if (logOptions != null)
            {
                if (logOptions.Encoding is not ("auto" or "utf8" or "gbk") || logOptions.View is not ("panel" or "node" or "raw") ||
                    logOptions.Keywords == null || logOptions.Keywords.Length > 1024 || logOptions.Keywords.Any(char.IsControl))
                    throw new InvalidOperationException("请核对日志编码、视图和单行关键词。");
                parent.ExternalLogEncoding = logOptions.Encoding;
                parent.ExternalLogView = logOptions.View;
                parent.ExternalLogKeywordsText = logOptions.Keywords;
                if (parent.ExternalLogKeywordsText.Length > 1024) throw new InvalidOperationException("日志关键词过长。");
                parent.ExternalLogFollowTail = logOptions.FollowTail;
            }
        }
        else if (method is "wait-mode" or "wait-keep-game" or "replace-monitor" or "replace-monitor-keep")
        {
            if (method is "replace-monitor" or "replace-monitor-keep")
            {
                if (!LegacyMonitor(parent) || enabled != true || child != null || name == WaitModes.FireAndContinue ||
                    (method == "replace-monitor-keep") != (name == WaitModes.DirectProcess && parent.CloseGameOnScriptExit) ||
                    name == WaitModes.DirectProcess && executable != null)
                    throw new InvalidOperationException("请确认旧版监控的替换范围。原任务要求退出清理时，请另行确认是否保留游戏。");
                parent.WindowKeywords = [];
                parent.ProcessKeywords = [];
                parent.WindowProcessKeyword = null;
            }
            if (method is "wait-keep-game" or "replace-monitor-keep")
            {
                if (!parent.CloseGameOnScriptExit || enabled != true || name != WaitModes.DirectProcess || executable != null)
                    throw new InvalidOperationException("请确认等待脚本退出并保留游戏，或刷新任务设置。");
                parent.CloseGameOnScriptExit = false;
            }
            if (name is not (WaitModes.DirectProcess or WaitModes.FireAndContinue or WaitModes.ProcessName or WaitModes.WindowTitle or WaitModes.CmdlineKeyword) ||
                parent.WaitMode is not (WaitModes.DirectProcess or WaitModes.FireAndContinue or WaitModes.ProcessName or WaitModes.WindowTitle or WaitModes.CmdlineKeyword) ||
                LegacyMonitor(parent))
                throw new InvalidOperationException("请保留已有的目标监控方式，在原任务编辑器中调整。");
            if (name == WaitModes.FireAndContinue && (enabled != true || parent.HasEnabledSubtasks))
                throw new InvalidOperationException("请停用子任务，并确认启动后不再跟踪脚本。");
            if (name == WaitModes.ProcessName)
            {
                if (enabled != true || parent.HasEnabledSubtasks || string.IsNullOrWhiteSpace(executable) ||
                    Path.GetFileName(executable) != executable)
                    throw new InvalidOperationException("请停用子任务，并确认要观察的工作区程序。");
                parent.WaitProcessName = Path.GetFileName(_workspace.ProgramPath(executable));
            }
            else if (name is WaitModes.WindowTitle or WaitModes.CmdlineKeyword)
            {
                if (enabled != true || parent.HasEnabledSubtasks) throw new InvalidOperationException("请先停用子任务，并确认脚本监控范围。");
                parent.WaitProcessName = MonitorKeyword(executable);
            }
            else parent.WaitProcessName = "";
            parent.WaitMode = name;
        }
        else if (method == "task-game")
        {
            if (name != "confirm-owned-game" || enabled != true || parent.WaitMode != WaitModes.DirectProcess ||
                string.IsNullOrWhiteSpace(executable) || Path.GetFileName(executable) != executable)
                throw new InvalidOperationException("请选择等待脚本退出的任务，并确认另一个工作区游戏程序。");
            parent.GameProcess = executable;
            parent.CloseGameOnScriptExit = true;
        }
        else if (method == "remove-watchdog")
        {
            if (!parent.EnableWatchdog || enabled != false || name != "confirm-remove" || child != null)
                throw new InvalidOperationException("请确认移除当前脚本的旧版看门狗设置。");
            parent.EnableWatchdog = false;
        }
        else if (method == "task-stall")
        {
            parent.PreviewStallEnabled = parent.PreviewStallForceStop = true;
            parent.PreviewStallSeconds = seconds;
        }
        else if (method == "task-picture")
        {
            if (enabled == null || enabled.Value && (seconds is not (>= 60 and <= 3600) || parent.WaitMode == WaitModes.FireAndContinue))
                throw new InvalidOperationException("请设置 60 至 3600 秒的阈值，并选择等待脚本退出的方式。");
            if (parent.PreviewStallForceStop && name != "replace-force-stop")
                throw new InvalidOperationException("请先确认移除原有自动强停设置。");
            parent.PreviewStallEnabled = enabled.Value;
            parent.PreviewStallForceStop = false;
            if (enabled.Value) parent.PreviewStallSeconds = seconds;
        }
        else if (method == "timeout")
        {
            if (seconds is not (>= 0 and <= 604800) || seconds % 60 != 0)
                throw new InvalidOperationException("超时须为 0 至 10080 整分钟。");
            if (name != null && name != TimeoutActions.Normalize(name)) throw new InvalidOperationException("不支持的超时处理方式。");
            parent.TimeoutMinutes = seconds.Value / 60;
            if (name != null) parent.TimeoutAction = name;
        }
        else
        {
            var step = child == null && method == "save-child" ? new SubtaskConfig { Kind = SubtaskConfig.ScriptKind } :
                items.SingleOrDefault(s => s.Id == child) ?? throw new InvalidOperationException("子任务已改变。");
            if (method == "delete-child") items.Remove(step);
            else if (method == "move-child")
            {
                if (destination is not int to || to < 0 || to >= items.Count) throw new InvalidOperationException("已到子任务列表边界。");
                items.Remove(step);
                items.Insert(to, step);
            }
            else
            {
                if (step.Kind != SubtaskConfig.ScriptKind || seconds is not (>= 0 and <= 3600) ||
                    string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl)) throw new InvalidOperationException("请核对子任务、名称和延时。");
                step.Name = name.Trim();
                step.DelaySeconds = seconds.Value;
                step.ScriptPath = _workspace.ProgramPath(executable);
                step.Enabled = enabled ?? step.Enabled;
                if (child == null) items.Add(step);
            }
        }
        if ((parent.WaitMode is WaitModes.FireAndContinue or WaitModes.ProcessName or WaitModes.WindowTitle or WaitModes.CmdlineKeyword) && parent.HasEnabledSubtasks)
            throw new InvalidOperationException("请先改为等待脚本退出，再启用子任务。");
        library.Save();
    }
}
