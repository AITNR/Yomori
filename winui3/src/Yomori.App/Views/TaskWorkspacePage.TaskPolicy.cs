using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.ViewModels;
using FailureLog = global::Yomori.Services.FailureLog;

namespace Yomori.Views;

public sealed partial class TaskWorkspacePage
{
    private static TextBlock PolicyNote(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    private void AddTaskPolicy(StackPanel host)
    {
        host.Children.Add(Tile("等待、监控与退出清理", Line(Glyph("\uE713", 19), Stack(
            Label("等待、监控与退出清理", bold: true), Label("转换旧监控，按通道核对清理和静止强停授权", 12, true)),
            Glyph("\uE76C", 12)), ReviewTaskPolicyAsync));
    }

    private async Task ReviewTaskPolicyAsync()
    {
        if (VM is not ITaskPolicyPage policies || !CanEditLibrary || LibraryDraft || _form.LibraryBusy ||
            Draft is not { IsScriptTask: true, IsLegacyMasTask: false } draft || Selected is not { Archived: false } saved)
        {
            Inform("暂时无法核对策略", "请先保存任务和排期，选择未归档的脚本，等待后台就绪。", InfoBarSeverity.Warning);
            return;
        }
        var generation = _loadGeneration;
        var library = _library;
        var calendar = _calendar;
        var revision = library.Document.Revision;
        var version = saved.Version;
        var task = saved.Task;
        var legacy = task.WindowKeywords.Count != 0 || task.ProcessKeywords.Count != 0 || task.WindowProcessKeyword != null;
        using var leave = new CancellationTokenSource();
        ContentDialog? showing = null;
        bool SamePage() => IsLoaded && !leave.IsCancellationRequested && _loadGeneration == generation && _page == LibraryTag &&
            ReferenceEquals(library, _library) && ReferenceEquals(calendar, _calendar) && ReferenceEquals(VM, policies) &&
            ReferenceEquals(Draft, draft) && ReferenceEquals(Selected, saved) && !saved.Archived && saved.Version == version &&
            library.SelectedId == saved.Id && library.Document.Revision == revision && calendar.Document.Revision == revision &&
            !_savingLibrary && !LibraryDraft && !_form.LibraryBusy;
        bool CurrentPage() => SamePage() && CanEditLibrary && VM.IsCurrentEditor(calendar);
        void Leaving(object sender, RoutedEventArgs e)
        {
            leave.Cancel();
            if (showing?.IsLoaded == true) showing.Hide();
        }
        async Task<bool> Prompt(string title, StackPanel content, string primary)
        {
            if (!CurrentPage()) return false;
            var dialog = new ContentDialog { Title = title, PrimaryButtonText = primary, CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close, Content = new ScrollViewer { Content = content, MaxHeight = 420,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled } };
            dialog.Loaded += (_, _) => { if (!CurrentPage()) dialog.Hide(); };
            showing = dialog;
            try { return await DialogHelper.ShowAsync(dialog) == ContentDialogResult.Primary && CurrentPage(); }
            finally { showing = null; }
        }

        Unloaded += Leaving;
        try
        {
            var actions = new List<(TaskPolicyAction Action, string Title)>
            {
                (TaskPolicyAction.Wait, legacy ? "替换旧版目标监控" : "设置等待方式或保留游戏"),
                (TaskPolicyAction.Picture, task.PreviewStallForceStop ? "移除静止强停并设置提醒" : "设置通道静止提醒"),
                (TaskPolicyAction.Game, "授权指定游戏退出清理"),
                (TaskPolicyAction.Stall, "授权通道静止强停")
            };
            if (task.EnableWatchdog) actions.Add((TaskPolicyAction.Watchdog, "移除旧版看门狗"));
            var operation = new ComboBox { Header = "操作", PlaceholderText = "选择要核对的项目", HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = actions.Select(a => a.Title).ToArray(), SelectedIndex = -1 };
            var queues = ChannelPicker();
            queues.Header = "本次授权的执行环境";
            queues.SelectedIndex = -1;
            queues.Visibility = Visibility.Collapsed;
            operation.SelectionChanged += (_, _) =>
            {
                queues.SelectedIndex = -1;
                queues.Visibility = Show(operation.SelectedIndex >= 0 && actions[operation.SelectedIndex].Action is TaskPolicyAction.Game or TaskPolicyAction.Stall);
            };
            var summary = $"{task.DisplayName} · 版本 {version} · {References().Count()} 条安排";
            var start = Stack(PolicyNote(summary), operation, queues,
                PolicyNote("更改任务设置会影响所有引用它的安排。退出清理和静止强停只授权给选中的执行环境。"));
            if (legacy) start.Children.Add(PolicyNote($"旧监控含 {task.WindowKeywords.Count} 条窗口关键词、{task.ProcessKeywords.Count} 条进程关键词" +
                (task.WindowProcessKeyword != null ? "和 OK 窗口规则" : "") + "。转换前无法启动。"));
            if (task.EnableWatchdog) start.Children.Add(PolicyNote("后台不支持旧版看门狗，移除前无法启动。"));
            if (!await Prompt("等待、监控与退出清理", start, "下一步")) return;
            if (operation.SelectedIndex < 0) throw new InvalidOperationException("请先选择操作。");
            var (action, title) = actions[operation.SelectedIndex];
            string? channel = null;
            if (action is TaskPolicyAction.Game or TaskPolicyAction.Stall)
            {
                if (queues.SelectedItem is not ComboBoxItem { Tag: string key }) throw new InvalidOperationException("请明确选择授权的执行环境。");
                channel = key;
            }
            var selection = new TaskPolicySelection(saved.Id, version, revision, action, channel);
            var environment = string.IsNullOrEmpty(channel) ? "本机" : $"{ChannelName(channel)}（{channel}）";
            async Task<TaskPolicyChoice?> Choose(TaskPolicyPreview preview)
            {
                if (action == TaskPolicyAction.Watchdog) return new();
                var panel = Stack(PolicyNote(summary));
                if (channel != null) panel.Children.Add(PolicyNote($"{environment} · {preview.Destination}\n脚本　{preview.Script}"));
                if (action == TaskPolicyAction.Wait)
                {
                    var modes = WaitModes.Items.Where(m => !legacy || m.Key != WaitModes.FireAndContinue).ToArray();
                    var mode = new ComboBox { Header = "完成判断", ItemsSource = modes.Select(m => m.Value).ToArray(),
                        SelectedIndex = legacy ? -1 : Array.FindIndex(modes, m => m.Key == task.WaitMode) };
                    var program = new ComboBox { Header = "工作区目标进程", ItemsSource = preview.Programs,
                        SelectedIndex = Array.IndexOf(preview.Programs, task.WaitProcessName) };
                    var keyword = new TextBox { Header = "本次脚本的匹配关键词", MaxLength = 100,
                        Text = task.WaitMode is WaitModes.WindowTitle or WaitModes.CmdlineKeyword ? task.WaitProcessName : "" };
                    string? Mode() => mode.SelectedIndex < 0 ? null : modes[mode.SelectedIndex].Key;
                    void UpdateFields()
                    {
                        program.Visibility = Show(Mode() == WaitModes.ProcessName);
                        keyword.Visibility = Show(Mode() is WaitModes.WindowTitle or WaitModes.CmdlineKeyword);
                    }
                    mode.SelectionChanged += (_, _) => UpdateFields();
                    UpdateFields();
                    panel.Children.Add(Stack(mode, program, keyword, PolicyNote("目标须先出现再连续消失 15 秒，启动程序也须退出。标题和命令行仅匹配本次脚本。请勿填写密码。")));
                    if (!await Prompt(title, panel, "核对变更")) return null;
                    var target = Mode() switch
                    {
                        WaitModes.ProcessName => program.SelectedItem as string,
                        WaitModes.WindowTitle or WaitModes.CmdlineKeyword => keyword.Text.Trim(),
                        _ => null
                    };
                    return new(Mode(), target);
                }
                if (action == TaskPolicyAction.Game)
                {
                    if (preview.Programs.Length == 0) throw new InvalidOperationException("没有可选择的其他工作区程序，请先核对程序和执行权限。");
                    var game = new ComboBox { Header = "脚本退出后要结束的程序", ItemsSource = preview.Programs, SelectedIndex = -1 };
                    panel.Children.Add(game);
                    if (!await Prompt(title, panel, "核对清理范围")) return null;
                    return new(Target: game.SelectedItem as string);
                }
                var stall = action == TaskPolicyAction.Stall;
                var enabled = new ToggleSwitch { Header = "通道运行时提醒", IsOn = task.PreviewStallEnabled && task.WaitMode != WaitModes.FireAndContinue,
                    IsEnabled = task.WaitMode != WaitModes.FireAndContinue };
                var seconds = new TextBox { Header = "连续静止秒数（60–3600）", Text = (task.PreviewStallSeconds ?? 60).ToString(), IsEnabled = stall || enabled.IsOn };
                enabled.Toggled += (_, _) => seconds.IsEnabled = enabled.IsOn;
                if (!stall) panel.Children.Add(enabled);
                panel.Children.Add(seconds);
                panel.Children.Add(PolicyNote(stall ? "正常菜单也可能静止。下一步请核对强制停止的目标。" : "仅提醒一次。通道需要开启后台静止提醒。本机和启动即完成的任务不计时。"));
                if (!await Prompt(title, panel, "核对变更")) return null;
                if (!stall && !enabled.IsOn) return new();
                if (!int.TryParse(seconds.Text, out var value) || value is < 60 or > 3600)
                    throw new InvalidOperationException("请输入 60 至 3600 的整数秒数。");
                return new(Seconds: value);
            }

            Task<bool> Confirm(TaskPolicyChoice choice, TaskPolicyPreview preview)
            {
                var keep = choice.Mode == WaitModes.DirectProcess && task.CloseGameOnScriptExit;
                var text = action switch
                {
                    TaskPolicyAction.Wait => (legacy ? "将清除旧窗口、进程关键词及 OK 规则，可能改变结束时间。\n" : "") +
                        WaitModes.Label(choice.Mode!) + (choice.Target == null ? "" : $" · {choice.Target}") +
                        (keep ? "。移除原退出清理，脚本退出后保留游戏。" : "") +
                        (choice.Mode == WaitModes.FireAndContinue ? "。后续任务可能同时运行。停止队列不会结束已脱离的脚本。" : ""),
                    TaskPolicyAction.Watchdog => "移除旧版看门狗。任务超时和画面静止设置保持原样。",
                    TaskPolicyAction.Picture => (task.PreviewStallForceStop ? "移除该任务在所有通道的静止强停。" : "") +
                        (choice.Seconds == null ? "关闭静止提醒。" : $"连续静止 {choice.Seconds} 秒后仅提醒一次。"),
                    TaskPolicyAction.Game => $"将替换游戏进程设置。脚本退出后，只强制结束本次脚本作业中路径匹配的 {choice.Target}，未保存的数据会丢失。",
                    _ => $"画面连续静止 {choice.Seconds} 秒且任务归属核实后，代理会强制停止本项脚本进程树并记为失败。正常等待也可能误触发，未保存的数据会丢失。"
                };
                var panel = Stack(PolicyNote(summary));
                if (channel != null) panel.Children.Add(PolicyNote($"本次仅授权　{environment} · {preview.Destination}\n脚本　{preview.Script}"));
                panel.Children.Add(PolicyNote(text));
                panel.Children.Add(PolicyNote("设置由所有引用此任务的安排共享。修改设置后请重新核对参数、回放与执行授权。重启后台、重连代理或关闭监测后需要重新授权对应操作。结果不明时不会自动重发。"));
                return Prompt(title + "？", panel, action switch
                {
                    TaskPolicyAction.Stall => "确认授权强停",
                    TaskPolicyAction.Game => "确认授权清理",
                    TaskPolicyAction.Picture when task.PreviewStallForceStop => "移除强停并保存",
                    TaskPolicyAction.Wait when keep => legacy ? "替换并保留游戏" : "保留游戏并保存",
                    TaskPolicyAction.Wait when legacy => "确认替换监控",
                    _ => "确认保存"
                });
            }
            var result = await policies.ReviewPolicyAsync(selection, Choose, Confirm, CurrentPage, leave.Token);
            if (!SamePage() || result == TaskPolicyResult.Cancelled) return;
            if (VM.CalendarReady && !VM.IsCurrentEditor(library)) LoadWorkspace();
            if (result == TaskPolicyResult.Unknown)
                Inform("操作结果待核实", "请先核对原操作、已保存的任务和通道状态。不会自动重发。", InfoBarSeverity.Warning);
            else if (result == TaskPolicyResult.Granted)
                Inform("已授权所选执行环境", $"{environment} · {title}。其他通道需分别核对。", InfoBarSeverity.Success);
            else Inform("任务策略已保存", "变更已回读，请在执行前重新核对相关授权。", InfoBarSeverity.Success);
        }
        catch (InvalidOperationException error)
        {
            if (SamePage())
            {
                FailureLog.Write("tasks.policy-validation", code: error.HResult, level: FailureLog.Level.Info, localOnly: true, coalesce: true);
                Inform("未提交策略", error.Message, InfoBarSeverity.Warning);
            }
        }
        catch (Exception error)
        {
            if (SamePage())
            {
                if (error is not OperationCanceledException { CancellationToken.IsCancellationRequested: true })
                    FailureLog.Write("tasks.review-policy-dialog", code: error.HResult, localOnly: true, coalesce: true);
                Inform("核对已终止", "请重新读取并确认任务、通道及授权状态。", InfoBarSeverity.Warning);
            }
        }
        finally { Unloaded -= Leaving; }
    }
}
