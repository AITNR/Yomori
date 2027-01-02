using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;
using Yomori.Helpers;

namespace Yomori;

internal static partial class HostMigrationDialog
{
    private const string SaveNew = "另存为新定义，保留旧脚本内容";
    private static string QueueSummary(MigrationQueueView view, IReadOnlyDictionary<int, string> choices)
    {
        var names = view.Targets.ToDictionary(t => t.Key, t => t.Label);
        return string.Join("\n", view.Rows.Select(r => $"{r.Label} → " +
            (!choices.TryGetValue(r.Row, out var key) ? "待选择" : key == "new" ? "另存为新定义" : names[key])));
    }

    internal static async Task<(bool Cancel, MigrationQueuePlan? Plan)> EditQueueAsync(XamlRoot root,
        string? location, MigrationQueueView view, MigrationQueuePlan? previous, string? error)
    {
        var choices = previous?.Choices.ToDictionary(c => c.Row, c => c.Target) ?? new Dictionary<int, string>();
        var panel = new StackPanel { Spacing = 10 };
        var dialog = CreateDialog(root, panel);
        dialog.Title = "逐行核对旧队列";
        dialog.PrimaryButtonText = "预览转换结果";
        dialog.SecondaryButtonText = "重新检查来源";
        dialog.CloseButtonText = "取消";
        if (!string.IsNullOrEmpty(location)) panel.Children.Add(Paragraph(location));
        if (!string.IsNullOrEmpty(error)) panel.Children.Add(Paragraph(error));
        panel.Children.Add(Paragraph($"日历修订 {view.Revision}。请逐行选择。关联已有定义会沿用其内容，同名脚本也需单独核对。" +
            "名称已脱敏，短标识用于区分。此步只预览，不写入或执行。"));
        var rows = new ComboBox { Header = "旧队列脚本行", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var row in view.Rows) rows.Items.Add(row.Label);
        var target = new ComboBox { Header = "处理方式", HorizontalAlignment = HorizontalAlignment.Stretch };
        target.Items.Add(SaveNew);
        foreach (var item in view.Targets) target.Items.Add("关联" + item.Label);
        var add = new Button { Content = "记录本行选择", IsEnabled = false };
        var remove = new Button { Content = "撤销本行选择", IsEnabled = false };
        var status = Paragraph("");
        var summary = Paragraph("");
        AutomationProperties.SetAutomationId(rows, "MigrationQueueRow");
        AutomationProperties.SetAutomationId(target, "MigrationQueueTarget");
        AutomationProperties.SetAutomationId(add, "MigrationQueueRecord");
        AutomationProperties.SetAutomationId(remove, "MigrationQueueUndo");
        void Refresh()
        {
            status.Text = $"已确认 {choices.Count} / {view.Rows.Length} 行";
            summary.Text = QueueSummary(view, choices);
            remove.IsEnabled = rows.SelectedIndex >= 0 && choices.ContainsKey(view.Rows[rows.SelectedIndex].Row);
            dialog.IsPrimaryButtonEnabled = choices.Count == view.Rows.Length && choices.Count > 0 && !add.IsEnabled;
        }
        rows.SelectionChanged += (_, _) => { target.SelectedIndex = -1; Refresh(); };
        target.SelectionChanged += (_, _) =>
        {
            add.IsEnabled = rows.SelectedIndex >= 0 && target.SelectedIndex >= 0;
            Refresh();
        };
        add.Click += (_, _) =>
        {
            if (rows.SelectedIndex < 0 || target.SelectedIndex < 0) return;
            choices[view.Rows[rows.SelectedIndex].Row] = target.SelectedIndex == 0 ? "new" : view.Targets[target.SelectedIndex - 1].Key;
            target.SelectedIndex = -1;
            int next = Array.FindIndex(view.Rows, r => !choices.ContainsKey(r.Row));
            if (next >= 0) rows.SelectedIndex = next;
            Refresh();
        };
        remove.Click += (_, _) =>
        {
            if (rows.SelectedIndex < 0) return;
            choices.Remove(view.Rows[rows.SelectedIndex].Row);
            target.SelectedIndex = -1;
            Refresh();
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(add);
        buttons.Children.Add(remove);
        panel.Children.Add(rows);
        panel.Children.Add(target);
        panel.Children.Add(buttons);
        panel.Children.Add(status);
        panel.Children.Add(summary);
        rows.SelectedIndex = 0;
        Refresh();
        var action = await DialogHelper.ShowAsync(dialog);
        if (action != ContentDialogResult.Primary) return (action != ContentDialogResult.Secondary, null);
        return (false, new MigrationQueuePlan(view.Source, view.SourceHash, view.Revision, view.Day,
            view.Rows.Select(r => new MigrationQueueChoice(r.Row, choices[r.Row])).ToArray()));
    }

    internal static Task<ContentDialogResult> ConfirmQueueAsync(XamlRoot root, MigrationQueueView view,
        MigrationQueuePlan plan, MigrationResult review)
    {
        var panel = new StackPanel { Spacing = 10 };
        var dialog = CreateDialog(root, panel);
        dialog.Title = "核对旧队列转换结果";
        dialog.PrimaryButtonText = "确认并准备切换";
        dialog.SecondaryButtonText = "返回修改";
        dialog.CloseButtonText = "取消";
        panel.Children.Add(Describe(review.Sources!.Single()));
        var created = plan.Choices.Count(c => c.Target == "new");
        panel.Children.Add(Paragraph($"新增 {created} 个定义，关联已有定义 {plan.Choices.Length - created} 行。只转换暂存副本。切换后仍需复核，也可撤回。"));
        panel.Children.Add(Paragraph(Reminder));
        panel.Children.Add(Paragraph(QueueSummary(view, plan.Choices.ToDictionary(c => c.Row, c => c.Target))));
        return DialogHelper.ShowAsync(dialog);
    }
}
