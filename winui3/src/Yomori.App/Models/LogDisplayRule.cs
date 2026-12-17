using System.IO.Enumeration;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Yomori.Services;

namespace Yomori.Models;

public sealed class LogDisplayRule
{
    private static readonly Regex CaptureReference = new(@"\$\{([A-Za-z][A-Za-z0-9_]*)\}", RegexOptions.NonBacktracking);
    private Regex? _matcher;
    private FailureLog.RepeatedStatus? _timeouts;
    private ExternalLogKind _kind;

    [JsonPropertyName("file")]
    public string FilePattern { get; set; } = string.Empty;

    [JsonPropertyName("contains")]
    public string? Contains { get; set; }

    [JsonPropertyName("regex")]
    public string? Pattern { get; set; }

    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = nameof(ExternalLogKind.Notice);

    internal void Compile()
    {
        if (string.IsNullOrWhiteSpace(FilePattern) || FilePattern.Length > 255 ||
            FilePattern.IndexOfAny("\\/:<>|\";".ToCharArray()) >= 0 || FilePattern is "." or ".." ||
            string.IsNullOrWhiteSpace(Text) || Text.Length > 240 ||
            (Contains is null) == (Pattern is null) ||
            (Contains is not null && (string.IsNullOrWhiteSpace(Contains) || Contains.Length > 240)) ||
            (Pattern is not null && (string.IsNullOrWhiteSpace(Pattern) || Pattern.Length > 400)) ||
            Kind is not ("Notice" or "Node" or "TaskStart" or "TaskDone" or "TaskFail" or "Warn"))
        {
            throw new InvalidDataException("无效的单行日志展示规则。");
        }

        _kind = Enum.Parse<ExternalLogKind>(Kind);
        if (Pattern is null) return;
        _matcher = new Regex(Pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
            TimeSpan.FromMilliseconds(10));
        var names = _matcher.GetGroupNames();
        foreach (Match reference in CaptureReference.Matches(Text))
        {
            if (!names.Contains(reference.Groups[1].Value, StringComparer.Ordinal))
                throw new InvalidDataException("日志展示文本引用了未定义的捕获字段。");
        }
    }

    internal LogDisplay? Match(string raw, string? fileName, string? configuredPattern)
    {
        if (raw.Length > 4096) return null;
        if (string.IsNullOrEmpty(fileName))
        {
            // 远程协议只有任务配置的文件模式。模式能唯一确定规则范围时才应用。
            if (!string.Equals(FilePattern, configuredPattern?.Trim(), StringComparison.OrdinalIgnoreCase)) return null;
        }
        else if (!FileSystemName.MatchesSimpleExpression(FilePattern, fileName, ignoreCase: true))
        {
            return null;
        }

        if (Contains is not null)
            return raw.Contains(Contains, StringComparison.Ordinal) ? new LogDisplay(Text, _kind) : null;
        if (_matcher is null) return null;
        try
        {
            var match = _matcher.Match(raw);
            _timeouts?.Observe(0);
            if (!match.Success) return null;
            var display = CaptureReference.Replace(Text, reference => match.Groups[reference.Groups[1].Value].Value);
            return new LogDisplay(display.Length <= 240 ? display : display[..239] + "…", _kind);
        }
        catch (RegexMatchTimeoutException error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.log-display-rule.match.e0938c8c", handledRoute: true);
            // The exception holds the original line and pattern. Retain only its numeric status.
            LazyInitializer.EnsureInitialized(ref _timeouts, static () =>
                new FailureLog.RepeatedStatus("log-display.match-timeout")).Observe(error.HResult);
            return null;
        }
    }
}
