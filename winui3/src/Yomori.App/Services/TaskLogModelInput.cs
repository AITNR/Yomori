using System.Text.RegularExpressions;

namespace Yomori.Services;

internal sealed record TaskLogModelInput(
    string Task,
    string Text,
    string[] Context,
    bool Focus = true,
    string DocMode = "");

internal static class TaskLogModelInputView
{
    private const string Clock = @"(?:(?:20\d{2}-\d\d-\d\d[T ])?\d\d:\d\d:\d\d(?:[.,]\d{1,6})?|<time>)";
    private static readonly Regex Prefix = new(@"^\s*(?:\[(?:[\w.-]+ )?" + Clock + @"\]|" + Clock + @")\s*(?:\|\s*)?\[?\s*(TRACE|DEBUG|INFO|WARN(?:ING)?|ERROR|CRITICAL|TRC|DBG|INF|WRN|ERR)\b\s*\]?\s*(?:\|\s*)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Header = new(@"^\s*\[\s*(cfg|inst|src|op|pid|tid|thread|process|logger|scope)=[^\]\r\n]{0,240}\]\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Namespace = new(@"^(?:[a-z][\w$-]*\.){2,}[\w$-]+:\s+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static TaskLogModelInput Normalize(TaskLogModelInput row) =>
        row with { Text = Message(row.Text), Context = row.Context.TakeLast(4).Select(Message).ToArray() };

    internal static bool HasTransport(string text) => Prefix.IsMatch(text);

    private static string Message(string text)
    {
        var prefix = Prefix.Match(text);
        if (!prefix.Success) return text;
        var body = text[prefix.Length..];
        for (var field = Header.Match(body); field.Success; field = Header.Match(body)) body = body[field.Length..];
        body = Namespace.Replace(body, string.Empty, 1);
        if (body.Length == 0) return text;
        var level = prefix.Groups[1].Value.ToUpperInvariant() switch
        {
            "TRC" => "TRACE", "DBG" => "DEBUG", "INF" => "INFO", "WRN" or "WARNING" => "WARN", "ERR" => "ERROR",
            var other => other,
        };
        return $"<time> {level} | {body}";
    }
}

internal sealed class TaskLogMiniMindPrompt(TaskLogTokenizer tokenizer)
{
    internal const int MaxTokens = 240;
    // b12977 release tokenizer, exported by the frozen training prompt_view.py.
    private static readonly int[] Prefix = [1,118,4849,234,1547,1958,2800,1372,302,51,1821,4601,459,989,1740,1616,294,52,1740,1725,294,53,1740,5294,294,54,1740,1996,294,55,1740,3403,5757,294,56,1740,388,2505,746,302,2848,1740,764,6302,1725,4863,5294,294,322,139,1107,464,2980,2033,758,51,302,2,234,1,832,311,234];
    private static readonly int[] Suffix = [2,234,1,1388,570,811,234,25,234,234,26,234,234];
    private readonly int[] _task = tokenizer.Encode("当前任务：");
    private readonly int[] _focus = tokenizer.Encode("任务执行中：");
    private readonly int[] _current = tokenizer.Encode("待判断：");
    private readonly int[] _newline = tokenizer.Encode("\n");

    internal int[] Encode(TaskLogModelInput input)
    {
        var row = TaskLogModelInputView.Normalize(input);
        var prompt = new List<int>(MaxTokens);
        prompt.AddRange(Prefix);
        if (row.Task.Length > 0)
        {
            prompt.AddRange(row.Focus ? _focus : _task);
            prompt.AddRange(tokenizer.Encode(row.Task).Take(12));
            prompt.AddRange(_newline);
        }
        foreach (var message in row.Context)
        {
            if (message.Length == 0) continue;
            prompt.AddRange(tokenizer.Encode(message).Take(22));
            prompt.AddRange(_newline);
        }
        prompt.AddRange(_current);
        prompt.AddRange(tokenizer.Encode(row.Text).Take(48));
        prompt.AddRange(Suffix);
        if (prompt.Count > MaxTokens) throw new InvalidDataException("MiniMind3 prompt exceeds token budget.");
        return prompt.ToArray();
    }
}
