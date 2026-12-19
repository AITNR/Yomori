using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Views;

public sealed partial class SettingsPage
{
    private async void OnManageScriptAccess(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || _unloaded) return;
        button.IsEnabled = false;
        try { await ManageScriptAccessAsync(); }
        catch (Exception error)
        {
            FailureLog.Write("settings.script-access", code: error.HResult, level: FailureLog.Level.Warning, localOnly: true);
            VM.AppendLog("[MCP] 无法完成授权，请检查任务和入口文件。");
        }
        finally { if (!_unloaded) button.IsEnabled = true; }
    }

    private async Task ManageScriptAccessAsync()
    {
        var config = VM.Config;
        var original = config.ManagedScriptProfiles;
        var profiles = original ?? [];
        bool Local(TaskConfig task) => config.Rdp.Channels.Any(c => c.Enabled && c.Id == task.ChannelId && RdpTargets.IsLocal(c.Host));
        bool Current() => !_unloaded && VM.Config == config && config.ManagedScriptProfiles == original && VM.CanEditMcpConfiguration;
        ManagedScriptProfile? Existing(TaskConfig task) => string.IsNullOrEmpty(task.McpTaskId) ? null :
            profiles.FirstOrDefault(p => string.Equals(p?.TaskId, task.McpTaskId, StringComparison.OrdinalIgnoreCase));
        var tasks = VM.Tasks.Where(t => t.IsScriptTask && (Existing(t) != null || (Local(t)
            && string.Equals(Path.GetExtension(t.ScriptPath), ".exe", StringComparison.OrdinalIgnoreCase)
            && ManagedScriptSettings.Adapters.Any(a => string.IsNullOrEmpty(t.ScriptProjectId) || a.Script == t.ScriptProjectId)))).ToArray();
        async Task Notice(string message) => await DialogHelper.ShowAsync(new ContentDialog
            { Title = "脚本授权", Content = message, CloseButtonText = "知道了" });
        if (!Current()) { await Notice("请等待任务、下载或配置编辑结束后重试。"); return; }
        if (tasks.Length == 0) { await Notice("没有可授权的本机通道任务。请添加 OKWW-DualPC 专用启动程序，普通 OKWW 启动器不支持这项功能。"); return; }
        var choices = ManagedScriptSettings.Adapters.SelectMany(a => a.Presets.Select(p => (Adapter: a, Preset: p))).ToArray();
        var picker = new ComboBox { Header = "通道 / 任务", HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = tasks.Select(t => $"{t.ChannelId} / {t.DisplayName}" + (Existing(t) != null ? "（已授权）" : "")).ToArray() };
        var contract = new ComboBox { Header = "脚本版本和预设", HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = choices.Select(c => $"{c.Adapter.Script} {c.Adapter.Version} / {c.Preset}").ToArray() };
        var all = new ToggleSwitch { OnContent = "", OffContent = "", MinWidth = 0 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(all, "同时授权使用同一程序的兼容任务");
        var scope = new Grid { ColumnSpacing = 8 };
        scope.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        scope.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        scope.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var help = new Yomori.Views.Controls.HelpTip
        {
            Title = "批量授权范围",
            Body = "仅授权本次核对通过、使用同一程序的任务，不包括以后新增的任务。请选择 OKWW-DualPC 专用启动程序，不要选择普通 OKWW 启动器。",
        };
        Grid.SetColumn(help, 1);
        Grid.SetColumn(all, 2);
        scope.Children.Add(new TextBlock { Text = "同时授权使用同一程序的兼容任务", TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
        scope.Children.Add(help);
        scope.Children.Add(all);
        var info = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        var panel = new StackPanel { Spacing = 10, Children = { picker, info, contract, scope } };
        var dialog = new ContentDialog { Title = "管理脚本授权", Content = panel, PrimaryButtonText = "核对入口",
            SecondaryButtonText = "撤销选中任务", CloseButtonText = "取消" };
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedIndex < 0) return;
            var t = tasks[picker.SelectedIndex];
            var old = Existing(t);
            info.Text = t.ScriptPath;
            dialog.IsSecondaryButtonEnabled = old != null;
            contract.SelectedIndex = Array.FindIndex(choices, c => (old?.PresetId ?? t.LaunchPresetId) == c.Preset
                && c.Adapter.Script == (old?.ScriptId ?? t.ScriptProjectId ?? c.Adapter.Script));
            all.IsOn = false;
        };
        picker.SelectedIndex = 0;
        var result = await DialogHelper.ShowAsync(dialog);
        if (result == ContentDialogResult.None || !Current() || picker.SelectedIndex < 0) return;
        var task = tasks[picker.SelectedIndex];
        var next = profiles.ToList();
        var ids = new List<(TaskConfig Task, string? Before, string After)>();
        if (result == ContentDialogResult.Secondary)
        {
            if (Existing(task) is not { } revoke) return;
            ManagedScriptSettings.Revoke(next, revoke.TaskId);
        }
        else
        {
            if (contract.SelectedIndex < 0) { await Notice("请选择与启动程序匹配的脚本版本和预设。"); return; }
            var (adapter, preset) = choices[contract.SelectedIndex];
            var path = task.ScriptPath;
            var digest = await Task.Run(() => ManagedScriptSettings.EntryDigest(path));
            if (!Current()) return;
            if (digest == null || path != task.ScriptPath) { await Notice("无法核对入口，未授权。"); return; }
            var selected = new List<(TaskConfig Task, string Path, ManagedScriptProfile Profile)>();
            foreach (var item in tasks.OrderByDescending(t => t == task))
            {
                if (item != task && !all.IsOn) continue;
                var old = Existing(item);
                var id = string.IsNullOrEmpty(item.McpTaskId) ? Guid.NewGuid().ToString("N") : item.McpTaskId;
                var draft = item.Clone();
                draft.McpTaskId = id;
                var profile = new ManagedScriptProfile(item.ChannelId, id, adapter.Script, preset, adapter.Version,
                    digest, adapter.Values[0], null);
                profile = ManagedScriptSettings.Reauthorize(profile, old);
                var conflict = ManagedScriptSettings.Conflict(draft, profile);
                if (!Local(item) || conflict != null || (item != task && old != null && old.PresetId != preset))
                {
                    if (item != task) continue;
                    await Notice($"不兼容：{conflict ?? "CHANNEL"}。要求本机通道、预设一致、直接等待进程、超时终止并继续，无额外参数、退出清理、外部日志、子任务和启动输入。");
                    return;
                }
                var entry = item.ScriptPath;
                if (entry != path && await Task.Run(() => ManagedScriptSettings.EntryDigest(entry)) != digest) continue;
                if (!Current()) return;
                selected.Add((item, entry, profile));
                ids.Add((item, item.McpTaskId, id));
                if (old != null) next.Remove(old);
                next.Add(profile);
            }
            var summary = string.Join("\n", selected.Select(x => $"{x.Profile.ChannelId} / {x.Task.DisplayName}：{x.Path}"));
            var previous = Existing(task)?.EntrySha256;
            var changed = previous != null && previous != digest ? $"原摘要：{previous}\n入口已变化，请重新核对。\n" : "";
            var confirm = new ContentDialog { Title = $"确认授权 {selected.Count} 个任务？",
                Content = new ScrollViewer { MaxHeight = 360, Content = new TextBlock { TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true, Text = $"{adapter.Script} {adapter.Version} / {preset}\n{changed}SHA-256：{digest}\n{summary}\n设置只在 AI 按通道启动任务时生效。" } },
                PrimaryButtonText = "确认授权", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
            if (await DialogHelper.ShowAsync(confirm) != ContentDialogResult.Primary || !Current()) return;
            if (!await Task.Run(() => selected.All(x => ManagedScriptSettings.CheckEntry(x.Profile, x.Path))) || !Current())
            {
                if (!_unloaded) await Notice("入口或任务状态已变化，未保存授权。请重新核对。");
                return;
            }
            foreach (var (target, entry, profile) in selected)
            {
                var clone = target.Clone();
                clone.McpTaskId = profile.TaskId;
                if (!VM.Tasks.Contains(target) || !Local(target) || target.ScriptPath != entry
                    || ManagedScriptSettings.Conflict(clone, profile) != null
                    || VM.Tasks.Any(t => t != target && string.Equals(t.McpTaskId, profile.TaskId, StringComparison.OrdinalIgnoreCase))
                    || next.Count(p => string.Equals(p?.TaskId, profile.TaskId, StringComparison.OrdinalIgnoreCase)) != 1)
                { await Notice("任务已变化或标识重复，请刷新后重试。"); return; }
            }
        }
        if (!Current() || ids.Any(x => x.Task.McpTaskId != x.Before)) return;
        if (!VM.TrySaveEdit("settings.script-access", Guid.NewGuid().ToString("N"), () =>
        {
            foreach (var x in ids) x.Task.McpTaskId = x.After;
            config.ManagedScriptProfiles = next;
        }, () =>
        {
            foreach (var x in ids) x.Task.McpTaskId = x.Before;
            config.ManagedScriptProfiles = original;
        }, syncStartup: false)) await Notice("保存失败，已恢复原授权。");
        else VM.AppendLog(ids.Count == 0 ? "[MCP] 已撤销脚本授权。" : $"[MCP] 已授权 {ids.Count} 个任务。");
    }
}
