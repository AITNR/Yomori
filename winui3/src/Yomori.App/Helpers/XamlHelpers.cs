// -*- coding: utf-8 -*-
using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Yomori.Helpers;

/// <summary>
/// XAML 侧要用的静态小函数。
///
/// <para>
/// 为什么放在 <c>Helpers</c> 而不是模型里：<c>Models/*.cs</c> 会被冒烟工程
/// <c>_smoke</c> 以 <c>Compile Include</c> 直接链进纯 .NET 工程，那里没有
/// <c>Microsoft.UI.Xaml</c>，模型一旦暴露 <see cref="Visibility"/> 就编不过。
/// 界面侧要「按布尔收起一块界面」时，走这里的静态函数绑定：
/// <c>Visibility="{x:Bind helpers:XamlHelpers.ToVisibility(SomeBool), Mode=OneWay}"</c>。
/// </para>
///
/// <para>
/// ⚠️ 优先用它，而不是 <c>x:Load</c>。<c>x:Load</c> 生成的是
/// <c>XamlMarkupHelper.UnloadObject()</c> + <c>FindName("名字")</c> 这一对：
/// 值变 false 时把控件从树里摘掉、模板部件全释放，变回 true 时再靠字符串找回来。
/// 2026-10-29 主控端在 <c>Microsoft.UI.Xaml.dll+0x1af9d5</c> 空指针崩过一次
/// （Toggled 里改绑定属性，同时这个带 x:Load 的 ToggleSwitch 正在被卸载），
/// 那个 <c>x:Name</c> 就是给 FindName 用的，去掉后此机制彻底不参与。
/// </para>
/// </summary>
public static class XamlHelpers
{
    /// <summary>true → <see cref="Visibility.Visible"/>，false → <see cref="Visibility.Collapsed"/>。</summary>
    public static Visibility ToVisibility(bool visible)
        => visible ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>true → Collapsed，false → Visible（成对图标切换用）。</summary>
    public static Visibility ToVisibilityInverse(bool visible)
        => visible ? Visibility.Collapsed : Visibility.Visible;

    // ---- O2：日志级别只读解析（不改 LogLines 数据源）----

    /// <summary>日志级别：Error / Warning / Success / Info（按内容关键字，保守判定）。</summary>
    public static string LogLevel(string? line)
    {
        var text = line ?? string.Empty;
        if (text.Contains("错误", StringComparison.Ordinal)
            || text.Contains("失败", StringComparison.Ordinal)
            || text.Contains("异常", StringComparison.Ordinal)
            || text.Contains("error", StringComparison.OrdinalIgnoreCase))
        {
            return "Error";
        }

        if (text.Contains("警告", StringComparison.Ordinal)
            || text.Contains("warn", StringComparison.OrdinalIgnoreCase))
        {
            return "Warning";
        }

        if (text.Contains("完成", StringComparison.Ordinal)
            || text.Contains("成功", StringComparison.Ordinal)
            || text.Contains("已保存", StringComparison.Ordinal))
        {
            return "Success";
        }

        return "Info";
    }

    public static string LogBadgeText(string? line) => LogLevel(line) switch
    {
        "Error" => "错误",
        "Warning" => "警告",
        "Success" => "完成",
        _ => "信息",
    };

    public static string LogBadgeGlyph(string? line) => LogLevel(line) switch
    {
        "Error" => "\uE711",
        "Warning" => "\uE814",
        "Success" => "\uE73E",
        _ => "\uF138",
    };

    public static Brush LogBadgeBrush(string? line) => new SolidColorBrush(LogLevel(line) switch
    {
        "Error" => Windows.UI.Color.FromArgb(0xFF, 0xFF, 0x5B, 0x5B),
        "Warning" => Windows.UI.Color.FromArgb(0xFF, 0xE8, 0xA3, 0x3A),
        "Success" => Windows.UI.Color.FromArgb(0xFF, 0x6C, 0xCB, 0x8C),
        _ => Windows.UI.Color.FromArgb(0xFF, 0x7A, 0x7A, 0x85),
    });

    /// <summary>拆出 [HH:mm:ss] 时间；没有前缀则留空。</summary>
    public static string LogTime(string? line)
    {
        var text = line ?? string.Empty;
        var end = text.IndexOf(']');
        return end > 0 ? text[1..end] : string.Empty;
    }

    /// <summary>去掉 [HH:mm:ss] 前缀后的正文。</summary>
    public static string LogMessage(string? line)
    {
        var text = line ?? string.Empty;
        var end = text.IndexOf(']');
        return end > 0 && end + 2 <= text.Length ? text[(end + 2)..] : text;
    }
}
