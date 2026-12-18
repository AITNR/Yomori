using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Views;

public sealed partial class ScriptSettingsPage
{
    private TaskConfig? _keywordTask;
    private KeywordFallbackResult? _keywordIdle;
    private KeywordFallbackResult? _keywordRunning;
    private bool _keywordBusy;

    private void RefreshKeywordTasks(LaunchProject? project = null)
    {
        var items = App.ViewModel.Tasks.Where(t => t.IsScriptTask).ToArray();
        var selected = project is null ? _keywordTask : items.FirstOrDefault(t => TaskUsesProject(t, project));
        if (selected is not null && !items.Contains(selected)) selected = null;
        if (!ReferenceEquals(selected, _keywordTask)) SetKeywordTask(selected);
        Sync(() =>
        {
            KeywordTaskPicker.Items.Clear();
            foreach (var task in items)
            {
                var scope = string.IsNullOrEmpty(task.ChannelId) ? "本地" : task.ChannelDisplay;
                var row = Choice(task, $"{task.DisplayName} · {scope} · 第 {task.Order} 项");
                KeywordTaskPicker.Items.Add(row);
                if (ReferenceEquals(task, selected)) KeywordTaskPicker.SelectedItem = row;
            }
        });
        SyncKeywordControls();
    }

    private void KeywordTaskChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;
        SetKeywordTask((KeywordTaskPicker.SelectedItem as ComboBoxItem)?.Tag as TaskConfig);
        SyncKeywordControls();
    }

    private void SetKeywordTask(TaskConfig? task)
    {
        _keywordTask = task;
        _keywordIdle = _keywordRunning = null;
        KeywordButtonPicker.Items.Clear();
        KeywordIdlePicker.Items.Clear();
        KeywordRunningPicker.Items.Clear();
        KeywordStatus.Text = "";
    }

    private bool IsCurrentKeywordTask(TaskConfig task) => _loaded && ReferenceEquals(task, _keywordTask)
        && App.ViewModel.Tasks.Contains(task);

    private void SyncKeywordControls()
    {
        var task = _keywordTask;
        var present = task is not null && IsCurrentKeywordTask(task);
        var supported = present && KeywordFallbackBroker.CanConfigure(task!);
        var editable = supported && App.ViewModel.CanEditScripts && !_keywordBusy;
        var rule = task?.KeywordFallback;
        var bound = supported && rule is not null && RuleMatchesTask(rule, task!);
        KeywordTaskPicker.IsEnabled = !_keywordBusy && KeywordTaskPicker.Items.Count > 0;
        KeywordToggle.IsEnabled = present && !_keywordBusy && (task!.KeywordFallbackEnabled || (editable && bound));
        Sync(() => KeywordToggle.IsOn = task?.KeywordFallbackEnabled == true);
        KeywordCaptureIdle.IsEnabled = editable;
        KeywordCaptureRunning.IsEnabled = editable && _keywordIdle?.LimitedTarget == true;
        KeywordSaveBinding.IsEnabled = editable && _keywordIdle?.LimitedTarget == true && _keywordRunning?.LimitedTarget == true
            && KeywordButtonPicker.Items.Count > 0 && KeywordIdlePicker.Items.Count > 0 && KeywordRunningPicker.Items.Count > 0;
        KeywordReset.IsEnabled = editable && rule?.IsComplete() == true && KeywordFallbackBroker.HasUnconfirmed(rule.ImagePath);
        KeywordSummary.Text = !present ? "请选择要单独配置的脚本任务。" :
            !supported ? "只支持无启动命令、无自动回车、直接等待进程的本地 EXE。此任务仍按原方式启动。" :
            bound ? $"已校准「{rule!.Button!.Name}」。{(task!.KeywordFallbackEnabled ? "已开启本任务的兜底。" : "保持关闭，开启后才生效。")}" :
            "尚未校准。先只读采集空闲页，再手动试跑并采集运行页。没有确认的按钮不会被点击。";
    }

    private static bool RuleMatchesTask(KeywordFallbackRule rule, TaskConfig task)
    {
        try
        {
            return rule.IsComplete() && rule.ImagePath.Equals(KeywordFallbackBroker.ImageOf(task), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error)
        {
            FailureLog.Write("script-settings.keyword-rule-identity", error, localOnly: true);
            return false;
        }
    }

    private async void KeywordCaptureIdleClicked(object sender, RoutedEventArgs e) => await CaptureKeywordPage(false);
    private async void KeywordCaptureRunningClicked(object sender, RoutedEventArgs e) => await CaptureKeywordPage(true);

    private async Task CaptureKeywordPage(bool running)
    {
        if (_keywordTask is not { } task || !IsCurrentKeywordTask(task) || _keywordBusy || !App.ViewModel.CanEditScripts ||
            !KeywordFallbackBroker.CanConfigure(task)) return;
        _keywordBusy = true;
        SyncKeywordControls();
        KeywordStatus.Text = running
            ? "4 秒后只读采集。现在切到已由你手动启动的脚本运行页。"
            : "4 秒后只读采集。现在切到目标脚本的空闲执行页。";
        try
        {
            var image = KeywordFallbackBroker.ImageOf(task);
            await Task.Delay(4000);
            if (!IsCurrentKeywordTask(task) || !App.ViewModel.CanEditScripts) return;
            var result = await KeywordFallbackBroker.PreviewAsync(image, CancellationToken.None);
            if (!IsCurrentKeywordTask(task) || !App.ViewModel.CanEditScripts) return;
            if (result.Code != "preview") { KeywordStatus.Text = KeywordFallbackBroker.Explain(result.Code); return; }
            if (running)
            {
                if (_keywordIdle is not { } idle || idle.WindowClass != result.WindowClass || idle.WindowName != result.WindowName ||
                    idle.ImageSha256 != result.ImageSha256)
                {
                    KeywordStatus.Text = "程序、版本或窗口已换，无法绑定两种状态。请重新采集。";
                    return;
                }
                _keywordRunning = result;
                FillKeywordPicker(KeywordRunningPicker, result.Markers.Where(marker =>
                    !idle.Markers.Any(other => KeywordFallbackRule.SamePath(other, marker))));
                KeywordStatus.Text = KeywordRunningPicker.Items.Count > 0 ? "请选择仅在任务运行时出现的标记。"
                    : "没有找到新的唯一运行标记，不能开启自动点击。";
            }
            else
            {
                _keywordIdle = result;
                _keywordRunning = null;
                FillKeywordPicker(KeywordButtonPicker, result.Buttons);
                FillKeywordPicker(KeywordIdlePicker, result.Markers);
                KeywordRunningPicker.Items.Clear();
                KeywordStatus.Text = result.LimitedTarget
                    ? $"读取到 {result.Buttons.Length} 个关键词候选。请确认按钮及明确的空闲标记。"
                    : $"读取到 {result.Buttons.Length} 个关键词候选。目标窗口不是普通权限，本版只能预览，不可开启点击。";
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("script-settings.keyword-capture", error, localOnly: true);
            if (IsCurrentKeywordTask(task)) KeywordStatus.Text = "读取失败。没有触发目标控件。";
        }
        finally
        {
            _keywordBusy = false;
            if (_loaded) SyncKeywordControls();
        }
    }

    private static void FillKeywordPicker(ComboBox picker, IEnumerable<KeywordFallbackNode> nodes)
    {
        picker.Items.Clear();
        foreach (var node in nodes)
        {
            var parent = node.Path.SkipLast(1).LastOrDefault();
            var label = $"{node.Name} · {parent?.Name ?? "窗口"} · {node.Path[^1].Id}";
            if (node.Type == "Button")
                label = (KeywordFallbackRule.KeywordRank(node.Name) == 2 ? "[优先] " : "[待核验] ") + label;
            picker.Items.Add(Choice(node, label));
        }
    }

    private async void KeywordSaveBindingClicked(object sender, RoutedEventArgs e)
    {
        if (_keywordTask is not { } task || !IsCurrentKeywordTask(task) || !App.ViewModel.CanEditScripts ||
            !KeywordFallbackBroker.CanConfigure(task) || _keywordIdle is not { LimitedTarget: true } idle ||
            _keywordRunning is not { LimitedTarget: true } ||
            (KeywordButtonPicker.SelectedItem as ComboBoxItem)?.Tag is not KeywordFallbackNode button ||
            (KeywordIdlePicker.SelectedItem as ComboBoxItem)?.Tag is not KeywordFallbackNode idleMarker ||
            (KeywordRunningPicker.SelectedItem as ComboBoxItem)?.Tag is not KeywordFallbackNode running) return;
        try
        {
            var rule = new KeywordFallbackRule
            {
                Version = KeywordFallbackRule.CurrentVersion, Key = Guid.NewGuid().ToString("N"),
                ImagePath = KeywordFallbackBroker.ImageOf(task), ImageSha256 = idle.ImageSha256,
                WindowClass = idle.WindowClass, WindowName = idle.WindowName, Button = button.Clone(),
                Idle = idleMarker.Clone(), Running = running.Clone(),
            };
            if (!rule.IsComplete() || KeywordFallbackBroker.HasUnconfirmed(rule.ImagePath))
            { KeywordStatus.Text = "校准无效，或有上次未确认的尝试，请先核对脚本状态。"; return; }

            var answer = await DialogHelper.ShowMessageAsync("确认启动按钮用途",
                "仅当你已经手动验证该按钮确实执行任务、两个状态标记确实不同，且无参数启动不会自动执行，才保存。保存不会点击，也不会立即开启。",
                primaryText: "已验证，保存", closeText: "取消");
            if (answer != ContentDialogResult.Primary || !IsCurrentKeywordTask(task) || !App.ViewModel.CanEditScripts ||
                !RuleMatchesTask(rule, task) || !KeywordFallbackBroker.CanConfigure(task)) return;

            var old = task.KeywordFallback;
            var wasEnabled = task.KeywordFallbackEnabled;
            task.KeywordFallback = rule;
            task.KeywordFallbackEnabled = false; // New calibration must be explicitly enabled, even when replacing a rule.
            if (!App.ViewModel.SaveConfig())
            {
                task.KeywordFallback = old;
                task.KeywordFallbackEnabled = wasEnabled;
                KeywordStatus.Text = "保存失败，原配置已恢复。";
            }
            else
            {
                if (old is not null) KeywordFallbackBroker.SetEnabled(old, false);
                KeywordStatus.Text = "校准已保存。此任务的开关仍是关闭，可单独开启。";
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("script-settings.keyword-save", error, localOnly: true);
            KeywordStatus.Text = "保存失败。";
        }
        finally { if (_loaded) SyncKeywordControls(); }
    }

    private void KeywordToggled(object sender, RoutedEventArgs e)
    {
        if (_syncing || _keywordTask is not { } task || !IsCurrentKeywordTask(task)) return;
        var proposed = KeywordToggle.IsOn;
        if (proposed == task.KeywordFallbackEnabled) return;
        var rule = task.KeywordFallback;
        if (proposed && (rule is null || !RuleMatchesTask(rule, task) || !KeywordFallbackBroker.CanConfigure(task)
            || !App.ViewModel.CanEditScripts || KeywordFallbackBroker.HasUnconfirmed(rule.ImagePath)))
        {
            KeywordStatus.Text = "尚未校准、正在运行队列，或上次尝试未确认；无法开启。";
            SyncKeywordControls();
            return;
        }
        if (!proposed && rule is not null) KeywordFallbackBroker.SetEnabled(rule, false);
        task.KeywordFallbackEnabled = proposed;
        if (!App.ViewModel.SaveConfig())
        {
            task.KeywordFallbackEnabled = !proposed;
            if (rule is not null) KeywordFallbackBroker.SetEnabled(rule, !proposed);
            KeywordStatus.Text = "保存失败，已恢复原开关。";
        }
        else
        {
            if (rule is not null) KeywordFallbackBroker.SetEnabled(rule, proposed);
            KeywordStatus.Text = proposed ? "仅此脚本任务已开启。" : "已关闭后续触发；不会中断已运行的任务。";
        }
        SyncKeywordControls();
    }

    private async void KeywordResetClicked(object sender, RoutedEventArgs e)
    {
        if (_keywordTask is not { KeywordFallback: { } rule } task || !IsCurrentKeywordTask(task) ||
            !App.ViewModel.CanEditScripts) return;
        var answer = await DialogHelper.ShowMessageAsync("清除未确认记录",
            "请先确认任务没有运行，并已关闭目标脚本。清除后下一次运行可重新尝试；现在不会点击。",
            primaryText: "已检查，清除", closeText: "取消");
        if (answer != ContentDialogResult.Primary || !IsCurrentKeywordTask(task) || !App.ViewModel.CanEditScripts) return;
        try
        {
            KeywordFallbackBroker.ResetUnconfirmed(rule.ImagePath);
            KeywordStatus.Text = "未确认记录已清除。";
        }
        catch (Exception error)
        {
            FailureLog.Write("script-settings.keyword-reset", error, localOnly: true);
            KeywordStatus.Text = "未清除。请先关闭目标程序，确认没有其他运行正在等待。";
        }
        SyncKeywordControls();
    }
}

