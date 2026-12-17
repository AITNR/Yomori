using Microsoft.UI.Xaml.Media;
using Yomori.Services;

namespace Yomori.ViewModels;

/// <summary>真实进入视口后才解析时间、正文并取 UI 线程上的共享色刷。</summary>
public sealed class LogLineView
{
    [ThreadStatic] private static SolidColorBrush? s_error;
    [ThreadStatic] private static SolidColorBrush? s_warning;
    [ThreadStatic] private static SolidColorBrush? s_success;
    [ThreadStatic] private static SolidColorBrush? s_info;
    private string? _time;
    private string? _message;

    public LogLineView(string text) : this(text ?? string.Empty, LogDisplayWindow<LogLineView>.Level(text ?? string.Empty)) { }

    internal LogLineView(string text, string level)
    {
        Text = text;
        Level = level;
    }

    public string Text { get; }
    public string Level { get; }
    public string Time { get { Parse(); return _time!; } }
    public string Message { get { Parse(); return _message!; } }
    public string BadgeText => Level switch { "Error" => "错误", "Warning" => "警告", "Success" => "完成", _ => "信息" };
    public string Glyph => Level switch { "Error" => "\uE711", "Warning" => "\uE814", "Success" => "\uE73E", _ => "\uF138" };
    public Brush LevelBrush => Level switch
    {
        "Error" => s_error ??= new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xFF, 0x5B, 0x5B)),
        "Warning" => s_warning ??= new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xE8, 0xA3, 0x3A)),
        "Success" => s_success ??= new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x6C, 0xCB, 0x8C)),
        _ => s_info ??= new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x7A, 0x7A, 0x85)),
    };

    private void Parse()
    {
        if (_time is not null) return;
        var end = Text.StartsWith('[') ? Text.IndexOf(']') : -1;
        _time = end > 0 ? Text[1..end] : string.Empty;
        var first = end + 1;
        if (first < Text.Length && Text[first] == ' ') first++;
        _message = end > 0 ? Text[first..] : Text;
    }
}
