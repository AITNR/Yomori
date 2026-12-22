// -*- coding: utf-8 -*-
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;

namespace Yomori.Views.Converters;

/// <summary>
/// 状态第二/第一编码：把统一的 StatusTone 字符串映射到语义色 brush。
/// 色点、图标、文案共用同一个 StatusTone，保证一次变更三者同步。
///
/// ⚠️ 放在 Views/Converters（App 工程内）：Models/Helpers 会被 _smoke 工程
/// 直接 Compile Include，里面不能出现 Microsoft.UI.Xaml 类型。
/// </summary>
public sealed class StatusToneToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        var resources = Microsoft.UI.Xaml.Application.Current?.Resources;
        var key = (value as string) switch
        {
            "Running" => "YomoriUiAccentBrush",
            "Paused" => "YomoriWarningBrush",
            "Completed" => "YomoriSuccessBrush",
            "Failed" => "YomoriDangerSemanticBrush",
            "Warning" => "YomoriWarningBrush",
            "Timeout" => "YomoriWarningBrush",
            "Stopped" => "YomoriIdleDecorBrush",
            _ => "YomoriIdleDecorBrush", // Idle / 未知
        };

        if (resources is not null
            && resources.TryGetValue(key, out var brush)
            && brush is Brush result)
        {
            return result;
        }

        // 资源缺失时给透明，绝不用纯白兜底（深色界面上纯白会误导为强调态）
        return new SolidColorBrush(new Windows.UI.Color { A = 0, R = 0, G = 0, B = 0 });
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}
