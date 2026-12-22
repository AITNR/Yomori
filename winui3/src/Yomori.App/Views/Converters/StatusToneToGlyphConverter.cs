// -*- coding: utf-8 -*-
using Microsoft.UI.Xaml.Data;

namespace Yomori.Views.Converters;

/// <summary>
/// 状态第二编码：StatusTone → Segoe Fluent / MDL2 字形。
/// 码位由 Phase 1 用 Pillow 渲染 + 肉眼核对（segmdl2.ttf / SegoeIcons.ttf 双字体验过）：
///   E768 播放三角 / E769 双竖线 / E73E 细对勾 / E711 细叉 /
///   E814 三角警告 / F138 纯空心圆环 / E71A 方块
/// 明确避开：E73D（黑底白对勾方块）、E8FF（虚线框）、E8BB（粗叉）、
/// E783（圆圈感叹号）、E897（问号）、E915/E91F/F136/F137（实心圆）、E7C8（靶心）。
/// FontIcon 不显式指定 FontFamily，沿用项目现有写法（MainWindow.xaml:302-304）。
/// </summary>
public sealed class StatusToneToGlyphConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => (value as string) switch
        {
            "Running" => "\uE768",
            "Paused" => "\uE769",
            "Completed" => "\uE73E",
            "Failed" => "\uE711",
            "Warning" => "\uE814",
            "Timeout" => "\uE814",
            "Stopped" => "\uE71A",
            _ => "\uF138", // Idle / 未知：纯空心圆环
        };

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}
