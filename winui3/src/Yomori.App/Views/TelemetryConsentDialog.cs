// -*- coding: utf-8 -*-
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Yomori.Views;

/// <summary>
/// 首次启动的使用数据告知弹窗（计划书 §7.1）。
/// 由 App.OnLaunched 通过 DialogHelper.ShowAsync 显示一次。
/// </summary>
public sealed class TelemetryConsentDialog : ContentDialog
{
    public TelemetryConsentDialog()
    {
        Title = "帮助改进 Yomori";
        PrimaryButtonText = "同意并继续";
        CloseButtonText = "暂不";
        DefaultButton = ContentDialogButton.Primary;

        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            Text = "Yomori 会上报匿名使用数据，用于了解系统兼容性与功能使用情况。",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(new TextBlock
        {
            Text = "采集：Windows 版本、CPU/内存/显卡/屏幕/系统盘、使用时长、页面与任务使用次数。\n" +
                   "不采集：用户名、计算机名、IP、MAC、磁盘序列号、已安装软件、窗口标题、文件路径、剪贴板和键盘输入。",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(new TextBlock
        {
            Text = "使用随机安装标识统计活跃用户，不含任何可识别个人身份的信息。可在「设置 → 使用数据统计」中随时关闭。",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.75,
            FontSize = 12,
        });
        Content = panel;
    }
}
