using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;
using Yomori.Helpers;

namespace Yomori;

internal static partial class HostMigrationDialog
{
    private static TextBlock Paragraph(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    private const string Reminder = "密码和令牌不复制。旧脚本保留原路径，连接和执行前需单独核对。";

    private static string Counts(string label, int main, int other, string unit)
    {
        string difference = main == other ? "数量相同" : main > other ? $"主来源多 {main - other} {unit}" : $"主来源少 {other - main} {unit}";
        return $"{label}    主来源 {main} {unit} / 原件 {other} {unit}（{difference}）";
    }

    private static StackPanel Describe(MigrationSource source, string? heading = null, MigrationSource? main = null)
    {
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(Paragraph(heading ?? source.Location));
        if (source.LastUsed != default) panel.Children.Add(Paragraph($"最近修改 {source.LastUsed.LocalDateTime:g}"));
        if (!source.Selectable && heading != null) panel.Children.Add(Paragraph("此来源不可选"));
        // Discover uses “无” and zero placeholders for a launch record without a configuration.
        if (!source.Selectable && source.Next == "无")
            panel.Children.Add(Paragraph("没有可核对的配置，任务、通道、认领、未决和下一计划均未知。"));
        else if (main == null)
        {
            panel.Children.Add(Paragraph(source.Channels.Length == 0 ? "无远程通道" : "通道  " + string.Join("、", source.Channels)));
            panel.Children.Add(Paragraph($"任务 {source.Tasks} 项，已有认领 {source.Claims} 条，未决 {source.Pending} 条"));
            panel.Children.Add(Paragraph("下一计划  " + source.Next));
        }
        else
        {
            panel.Children.Add(Paragraph(Counts("任务", main.Tasks, source.Tasks, "项")));
            panel.Children.Add(Paragraph(Counts("脱敏通道", main.Channels.Length, source.Channels.Length, "个")));
            if (source.Channels.Length > 0)
            {
                string status = main.Channels.SequenceEqual(source.Channels, StringComparer.Ordinal) ? "显示一致" : "显示不同";
                panel.Children.Add(Paragraph($"原件通道（{status}）  " + string.Join("、", source.Channels)));
            }
            panel.Children.Add(Paragraph(Counts("已有认领", main.Claims, source.Claims, "条")));
            panel.Children.Add(Paragraph(Counts("未决", main.Pending, source.Pending, "条")));
            string next = main.Next == source.Next ? "显示一致" : "显示不同";
            panel.Children.Add(Paragraph($"下一计划（{next}）  主来源 {main.Next} / 原件 {source.Next}"));
        }
        if (source.Details.Length > 0) panel.Children.Add(Paragraph(source.Details));
        return panel;
    }

    private static ContentDialog CreateDialog(XamlRoot root, StackPanel panel) => new()
    {
        XamlRoot = root, Title = "找回原数据", CloseButtonText = "稍后处理",
        Content = new ScrollViewer { Content = panel, MaxHeight = Math.Max(160, root.Size.Height * .55),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }
    };

    internal static async Task<(string Action, string? Choice)> AskAsync(XamlRoot root, MigrationResult result)
    {
        if (result.State == "choose") return await ChooseAsync(root, result);
        var panel = new StackPanel { Spacing = 14 };
        var dialog = CreateDialog(root, panel);
        string primary = "cancel", secondary = "cancel";
        if (result.Message.Length != 0) panel.Children.Add(Paragraph(result.Message));
        switch (result.State)
        {
            case "rollback-preview":
            case "rollback-prepared":
                bool prepared = result.State == "rollback-prepared";
                dialog.Title = prepared ? "确认冻结当前数据" : "核对离线数据";
                foreach (var source in result.Sources ?? []) panel.Children.Add(Describe(source));
                dialog.PrimaryButtonText = prepared ? "确认冻结并交接" : "备份并核对转换";
                dialog.CloseButtonText = "取消";
                primary = prepared ? "rollback-release" : "rollback-prepare";
                break;
            case "offline":
                dialog.Title = "数据已冻结";
                dialog.PrimaryButtonText = "核对回退结果";
                primary = "rollback-verify";
                break;
            case "offline-complete":
                dialog.Title = "离线回退";
                dialog.CloseButtonText = "关闭";
                break;
            case "new":
                dialog.Title = "欢迎使用 Yomori";
                panel.Children.Add(Paragraph("未发现可用的旧数据。若曾使用绿色版或更换过目录，请先选择原程序目录。"));
                dialog.PrimaryButtonText = "开始初始化";
                dialog.SecondaryButtonText = "选择原目录";
                primary = "initialize";
                secondary = "folder";
                break;
            case "review":
            case "recover":
                dialog.Title = result.State == "review" ? "核对接回的数据" : "恢复上次切换";
                foreach (var source in result.Sources ?? []) panel.Children.Add(Describe(source));
                dialog.PrimaryButtonText = result.State == "review" ? "确认并保持暂停" : "继续核对";
                primary = result.State == "review" ? "accept" : "continue";
                if (result.CanRevert) { dialog.SecondaryButtonText = "撤回切换"; secondary = "revert"; }
                dialog.CloseButtonText = "稍后处理";
                break;
            case "reverted":
                dialog.Title = "已撤回切换";
                dialog.CloseButtonText = "关闭";
                break;
            default:
                dialog.Title = "暂时无法接入";
                dialog.PrimaryButtonText = "重新检查";
                dialog.SecondaryButtonText = "选择原目录";
                primary = "inspect";
                secondary = "folder";
                break;
        }
        var selected = await DialogHelper.ShowAsync(dialog);
        return selected switch
        {
            ContentDialogResult.Primary => (primary, null),
            ContentDialogResult.Secondary => (secondary, null),
            _ => ("cancel", null)
        };
    }

    private static async Task<(string Action, string? Choice)> ChooseAsync(XamlRoot root, MigrationResult result)
    {
        var sources = result.Sources ?? [];
        bool multiple = sources.Length > 1;
        while (true)
        {
            var panel = new StackPanel { Spacing = 14 };
            var dialog = CreateDialog(root, panel);
            dialog.PrimaryButtonText = multiple ? "查看来源差异" : "确认并准备切换";
            dialog.SecondaryButtonText = "选择原目录";
            dialog.IsPrimaryButtonEnabled = false;
            if (result.Message.Length != 0) panel.Children.Add(Paragraph(result.Message));
            panel.Children.Add(Paragraph("请选择要沿用的数据。只接入选中的一份，其余原件保留。核对完成前不会执行任务。"));
            int checkedIndex = -1;
            for (int i = 0; i < sources.Length; i++)
            {
                var source = sources[i];
                if (!multiple)
                {
                    panel.Children.Add(Describe(source));
                    checkedIndex = i;
                    dialog.IsPrimaryButtonEnabled = source.Selectable;
                    if (source.NeedsMapping) dialog.PrimaryButtonText = "核对旧队列";
                    continue;
                }
                int index = i;
                var option = new RadioButton
                {
                    GroupName = "MigrationSource", IsEnabled = source.Selectable,
                    Content = Describe(source, $"来源 {index + 1} · {source.Location}"), HorizontalContentAlignment = HorizontalAlignment.Stretch
                };
                AutomationProperties.SetAutomationId(option, $"MigrationSource{index + 1}");
                AutomationProperties.SetName(option, source.Location);
                AutomationProperties.SetHelpText(option, $"来源 {index + 1}，{source.Details}");
                option.Checked += (_, _) => { checkedIndex = index; dialog.IsPrimaryButtonEnabled = source.Selectable; };
                panel.Children.Add(option);
            }
            panel.Children.Add(Paragraph(Reminder));
            var action = await DialogHelper.ShowAsync(dialog);
            if (action == ContentDialogResult.Secondary) return ("folder", null);
            int selected = checkedIndex;
            if (action != ContentDialogResult.Primary || selected < 0 || !sources[selected].Selectable) return ("cancel", null);
            if (multiple)
            {
                var confirmation = await PreviewAsync(root, sources, selected);
                if (confirmation == ContentDialogResult.Secondary) continue;
                if (confirmation != ContentDialogResult.Primary) return ("cancel", null);
            }
            return ("select", sources[selected].Choice);
        }
    }

    private static Task<ContentDialogResult> PreviewAsync(XamlRoot root, MigrationSource[] sources, int selected)
    {
        var main = sources[selected];
        var panel = new StackPanel { Spacing = 14 };
        panel.Children.Add(Paragraph($"主来源 · {main.Location}"));
        panel.Children.Add(Paragraph($"只接入来源 {selected + 1}。其余 {sources.Length - 1} 份原件保留在原处，不合并、不覆盖。"));
        panel.Children.Add(Paragraph("这里只对照摘要，无法判断完整内容是否一致。数量相同也可能是不同记录。通道名已脱敏，可能重名，显示还受顺序和凭据状态影响。下一计划只对照时刻。"));
        panel.Children.Add(Describe(main, "主来源摘要"));
        for (int i = 0; i < sources.Length; i++)
        {
            if (i == selected) continue;
            var other = sources[i];
            panel.Children.Add(Describe(other, $"保留原件 {i + 1} · {other.Location}", main));
        }
        panel.Children.Add(Paragraph(Reminder));
        panel.Children.Add(Paragraph("确认后后台会重新核对来源。切换后仍需核对接回的数据，任务保持暂停。"));
        var dialog = CreateDialog(root, panel);
        dialog.Title = "核对来源差异";
        dialog.PrimaryButtonText = "确认并准备切换";
        if (main.NeedsMapping) dialog.PrimaryButtonText = "核对旧队列";
        dialog.SecondaryButtonText = "返回重选";
        dialog.CloseButtonText = "取消";
        return DialogHelper.ShowAsync(dialog);
    }
}
