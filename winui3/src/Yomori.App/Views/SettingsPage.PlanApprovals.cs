using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;
using Yomori.Helpers;
using Yomori.Services;
using Yomori.ViewModels;

namespace Yomori.Views;

public sealed partial class SettingsPage
{
    private bool _managingPlans;
    private static TextBlock PlanText(string value) => new() { Text = value, MaxWidth = 400, TextWrapping = TextWrapping.Wrap };
    private static string PlanDescription(PlanChoice plan)
    {
        var scope = plan.Scope switch
        {
            "daily" => "每日",
            { Length: 6 } s when s.StartsWith("week-", StringComparison.Ordinal) && s[5] is >= '0' and <= '6' =>
                "每周" + "一二三四五六日"[s[5] - '0'],
            _ => plan.Scope
        };
        return $"{scope} {plan.Time}\n" + string.Join("\n", plan.Queues.Select(q =>
            $"{q.Label} · {string.Join("、", q.Tasks)} · 程序 {string.Join("、", q.Programs.Select(i => i + 1))}"));
    }
    private static string PlanImage(ProgramApproval image, int index) =>
        $"{index + 1}. {image.Path}\n文件 ID {image.FileId} · {image.Size:N0} 字节\nSHA-256 {image.Sha256}";

    private async void OnPlanApprovals(object sender, RoutedEventArgs e)
    {
        if (_managingPlans || VM is not IPlanApprovalSettings settings || VM.SettingsState is not { } basis || _unloaded) return;
        _managingPlans = true;
        var generation = _loadGeneration;
        const string failed = "未能核实长期授权。请重新打开此页查看实际生效范围。";
        try
        {
            var status = await settings.PlanStatusAsync(basis);
            if (!IsCurrentLoad(generation)) return;
            if (status == null) { ShowSettingsStatus(failed); return; }
            var panel = new StackPanel { Spacing = 10 };
            panel.Children.Add(PlanText(status.Message));
            if (!basis.Automatic) panel.Children.Add(PlanText("请先在任务编排中启用日历自动运行。"));
            if (basis.Active != null) panel.Children.Add(PlanText("正在运行，待空闲后可重新选择。撤销会阻止后续自动认领。"));
            foreach (var plan in status.Plans) panel.Children.Add(PlanText(PlanDescription(plan)));
            foreach (var text in status.Programs.Select(PlanImage)) panel.Children.Add(PlanText(text));
            var dialog = new ContentDialog { Title = status.Active ? "长期计划授权 · 已生效" : "长期计划授权 · 未生效", XamlRoot = XamlRoot,
                Content = new ScrollViewer { Content = panel, MaxHeight = 460 }, CloseButtonText = "关闭",
                PrimaryButtonText = status.Saved ? "重新选择" : "选择计划", IsPrimaryButtonEnabled = basis.Automatic && basis.Active == null,
                SecondaryButtonText = status.Saved ? "撤销长期授权" : "", DefaultButton = ContentDialogButton.Close };
            var result = await DialogHelper.ShowAsync(dialog);
            if (result == ContentDialogResult.None || !IsCurrentLoad(generation)) return;
            bool enable = result == ContentDialogResult.Primary;
            if (!enable && (!await ConfirmHostSettingsAsync("撤销全部长期计划授权？",
                "立即阻止后续自动认领。已派发的任务和单独确认的本次权限不受影响。") || !IsCurrentLoad(generation))) return;
            var changed = await settings.SetPlanApprovalAsync(basis, enable, offer => ChoosePlansAsync(offer, generation));
            if (IsCurrentLoad(generation)) ShowSettingsStatus(changed?.Message ?? failed);
        }
        catch (OperationCanceledException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.settings-plan.cancel.3a83c6c7", handledRoute: true);
        }
        catch (Exception error)
        {
            if (IsCurrentLoad(generation))
            {
                FailureLog.Write("settings.plan-approval", code: error.HResult, localOnly: true, coalesce: true);
                ShowSettingsStatus(failed);
            }
        }
        finally { _managingPlans = false; }
    }

    private async Task<PlanApprovalSelection?> ChoosePlansAsync(PlanApprovalOffer offer, long generation)
    {
        if (!IsCurrentLoad(generation)) return null;
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(PlanText("保存将替换原长期授权。请逐项勾选时段、该时段全部队列和所用程序。正常重启后台后只按日历自动执行。配置、目标或程序发生变化需重新确认。"));
        panel.Children.Add(PlanText("不包含手动启动、输入、远程控制、修复、自动连接、注销或关机。带启动参数、回放、清理等需单独授权的任务无法长期启用。"));
        if (offer.Unavailable != 0 || offer.Plans.Length == 0)
            panel.Children.Add(PlanText($"可选时段 {offer.Plans.Length} 个，无法核实或不支持 {offer.Unavailable} 个。请核对定时规则、队列设置和脚本路径。"));
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "核对长期计划授权", Content = new ScrollViewer { Content = panel, MaxHeight = 460 },
            CloseButtonText = "取消", PrimaryButtonText = "保存所选范围", IsPrimaryButtonEnabled = false, DefaultButton = ContentDialogButton.Close };
        var channels = offer.Plans.SelectMany(p => p.Queues).DistinctBy(q => q.Channel).ToArray();
        CheckBox[] Boxes(string title, IEnumerable<string> values)
        {
            panel.Children.Add(PlanText(title));
            return values.Select(value =>
            {
                var box = new CheckBox { Content = PlanText(value), IsChecked = false };
                panel.Children.Add(box);
                return box;
            }).ToArray();
        }
        var plans = Boxes("自动时段", offer.Plans.Select(PlanDescription));
        var targets = Boxes("执行位置", channels.Select(q => q.Label));
        var images = Boxes("允许的程序", offer.Programs.Select(PlanImage));
        static int[] Pick(CheckBox[] boxes) => Enumerable.Range(0, boxes.Length).Where(i => boxes[i].IsChecked == true).ToArray();
        PlanApprovalSelection Selection() => new(Pick(plans), Pick(targets).Select(i => channels[i].Channel).ToArray(), Pick(images));
        void Update(object sender, RoutedEventArgs e) => dialog.IsPrimaryButtonEnabled = Selection().Matches(offer);
        foreach (var box in plans.Concat(targets).Concat(images)) { box.Checked += Update; box.Unchecked += Update; }
        return await DialogHelper.ShowAsync(dialog) == ContentDialogResult.Primary && IsCurrentLoad(generation) ? Selection() : null;
    }
}
