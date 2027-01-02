using System.Text.Json;
using Microsoft.UI.Xaml.Controls;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.ViewModels;

namespace Yomori.Views;

public sealed partial class TaskWorkspacePage
{
    // Save and save-on-leave both pass through PersistDraftAsync. This confirms a definition only.
    private async Task<bool> ConfirmDraftPolicyAsync(TaskConfig draft, TaskConfig? before)
    {
        static bool Legacy(TaskConfig task) => task.ProcessKeywords.Count > 0 || task.WindowKeywords.Count > 0 || task.WindowProcessKeyword != null;
        bool Reject(string message)
        {
            Inform("请核对任务策略", message, InfoBarSeverity.Warning);
            return false;
        }
        if (draft.TimeoutMinutes is < 0 or > 10080) return Reject("整项超时必须为 0 至 10080 的整数分钟。");
        var watch = draft.PreviewStallEnabled && draft.WaitMode != WaitModes.FireAndContinue;
        if (watch && draft.PreviewStallSeconds is < 60 or > 3600) return Reject("画面静止时间必须为 60 至 3600 的整数秒。");
        if (draft.WaitMode != WaitModes.DirectProcess && draft.HasEnabledSubtasks)
            return Reject("请停用子任务，或选择等待启动的进程退出。");
        var legacy = Legacy(draft);
        if (!legacy && draft.WaitMode == WaitModes.ProcessName && !TaskPolicyFlow.ProgramName(draft.WaitProcessName))
            return Reject("请填写工作区中的目标程序文件名，或从运行管理中选择等待目标。");
        if (!legacy && draft.WaitMode is (WaitModes.WindowTitle or WaitModes.CmdlineKeyword) &&
            (string.IsNullOrWhiteSpace(draft.WaitProcessName) || draft.WaitProcessName.Length > 100 || draft.WaitProcessName.Any(char.IsControl)))
            return Reject("请为本次脚本填写 1 至 100 个字符的标题或命令行关键词，不允许控制字符。");

        var messages = new List<string>();
        var replace = before != null && Legacy(before) && (!before.WindowKeywords.SequenceEqual(draft.WindowKeywords) ||
            !before.ProcessKeywords.SequenceEqual(draft.ProcessKeywords) || before.WindowProcessKeyword != draft.WindowProcessKeyword);
        var keep = before?.CloseGameOnScriptExit == true && !draft.CloseGameOnScriptExit && draft.WaitMode == WaitModes.DirectProcess;
        var removeForce = draft.PreviewStallForceStop && !draft.PreviewStallEnabled;
        if (replace) messages.Add("将替换或移除原有窗口、进程关键词或 OK 规则，可能改变任务结束时间。");
        if (before?.EnableWatchdog == true && !draft.EnableWatchdog) messages.Add("将移除旧版看门狗。");
        if (legacy || draft.EnableWatchdog) messages.Add("任务仍含旧监控或旧看门狗，后台会拒绝启动。保存后请到运行管理中转换或移除。");
        if (keep) messages.Add("所有引用此任务的队列都将等待脚本退出并保留游戏，原退出清理将被移除。");
        if (before?.UsesScriptExitCleanup == true && draft.WaitMode != WaitModes.DirectProcess)
            messages.Add("更改等待方式后，原脚本退出清理不再执行。请单独核对游戏是否退出。");
        if (draft.WaitMode == WaitModes.FireAndContinue && before?.WaitMode != draft.WaitMode)
            messages.Add("只确认启动，不等待执行结果。后续任务可能同时运行，停止队列也不会结束已脱离的脚本。");
        if (draft.TimeoutMinutes > 0 && draft.TimeoutAction == TimeoutActions.SkipAndContinue &&
            (before?.TimeoutAction != draft.TimeoutAction || before?.TimeoutMinutes != draft.TimeoutMinutes))
            messages.Add("超时后保留原脚本并继续，停止队列不会结束该脚本。");
        if (draft.UsesScriptExitCleanup && draft.HasScriptPath)
            messages.Add("脚本退出后将要求清理指定游戏。保存不会授权，执行前须为每个通道或本机核对目标程序。");
        if (removeForce || before?.PreviewStallForceStop == true && !draft.PreviewStallForceStop)
            messages.Add("将移除本任务所有通道的静止强停设置。");
        else if (draft.PreviewStallForceStop && watch)
            messages.Add("将保留静止强停设置。保存后须在运行管理中逐通道重新授权，否则无法启动对应通道。");
        if (messages.Count == 0) return true;

        var reviewed = JsonSerializer.Serialize(draft);
        var panel = Stack(PolicyNote($"{draft.DisplayName} · 本次保存影响所有引用此任务的安排。"));
        foreach (var message in messages) panel.Children.Add(PolicyNote(message));
        panel.Children.Add(PolicyNote("保存会清除已有的参数、回放、退出清理及静止强停授权。取消会保留草稿。"));
        var dialog = new ContentDialog
        {
            Title = "确认更改任务策略？", DefaultButton = ContentDialogButton.Close, CloseButtonText = "取消",
            PrimaryButtonText = removeForce ? "移除强停并保存" : keep ? "保留游戏并保存" : replace ? "替换监控并保存" : "确认保存",
            Content = new ScrollViewer { Content = panel, MaxHeight = 420, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }
        };
        if (await DialogHelper.ShowAsync(dialog) != ContentDialogResult.Primary || !IsLoaded || !CanEditLibrary ||
            !ReferenceEquals(draft, Draft) || !ReferenceEquals(before, Selected?.Task) || !_form.CommitLibraryFields()) return false;
        if (JsonSerializer.Serialize(draft) != reviewed) return Reject("确认期间任务内容已变，请核对草稿后重新保存。");
        if (removeForce) draft.PreviewStallForceStop = false;
        return true;
    }
}
