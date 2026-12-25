using Yomori.Models;

namespace Yomori.Services;

internal static class TaskLogMiniYuanYuanOutput
{
    private const double Threshold = 0.55;

    internal static TaskLogModelJudgment Decode(
        float[] sequence,
        float[] keywordLogits,
        TaskLogMiniYuanYuanPromptEncoded prompt,
        string text)
    {
        if (sequence.Length != 16 || keywordLogits.Length != prompt.Tokens.Length * 3)
            throw new InvalidDataException("MiniYuanYuan output shape is invalid.");

        var (flat, flatConfidence) = ArgMax(sequence.AsSpan(0, 6));
        var label = flatConfidence >= Threshold ? flat : 0;
        var (scope, scopeConfidence) = ArgMax(sequence.AsSpan(6, 3));
        var (phase, phaseConfidence) = ArgMax(sequence.AsSpan(9, 3));
        var (outcome, _) = ArgMax(sequence.AsSpan(12, 4));
        var keywords = DecodeKeywords(keywordLogits, prompt, text);
        var boundary = scope is 1 or 2 && phase is 1 or 2 &&
            scopeConfidence >= Threshold && phaseConfidence >= Threshold &&
            (phase == 1 || outcome is 1 or 2 or 3) &&
            keywords.Count > 0
            ? new TaskLogBoundaryResult(
                (TaskLogBoundaryScope)scope,
                (TaskLogBoundaryPhase)phase,
                phase == 2 ? (TaskLogBoundaryOutcome)outcome : TaskLogBoundaryOutcome.None,
                keywords)
            : null;
        return new TaskLogModelJudgment(label, boundary);
    }

    private static (int Index, double Confidence) ArgMax(ReadOnlySpan<float> values)
    {
        if (values.Length == 0) throw new InvalidDataException("Empty model logits.");
        var best = 0;
        for (var index = 0; index < values.Length; index++)
        {
            if (!float.IsFinite(values[index])) throw new InvalidDataException("Invalid model logit.");
            if (values[index] > values[best]) best = index;
        }
        double sum = 0;
        foreach (var value in values) sum += Math.Exp((double)value - values[best]);
        return (best, 1.0 / sum);
    }

    private static IReadOnlyList<TaskLogModelKeyword> DecodeKeywords(
        float[] keywordLogits,
        TaskLogMiniYuanYuanPromptEncoded prompt,
        string text)
    {
        var raw = new List<(int Start, int End)>();
        var activeStart = -1;
        var activeEnd = -1;
        for (var index = 0; index < prompt.CurrentSpans.Length; index++)
        {
            var tokenIndex = prompt.CurrentOffset + index;
            var tag = ArgMaxTag(keywordLogits.AsSpan(tokenIndex * 3, 3));
            var span = prompt.CurrentSpans[index];
            var start = span.Start;
            var end = span.Start + span.Length;
            if (tag == 1)
            {
                Flush();
                activeStart = start;
                activeEnd = end;
            }
            else if (tag == 2 && activeStart >= 0)
                activeEnd = end;
            else
                Flush();
        }
        Flush();

        var cleaned = new List<(int Start, int End)>();
        foreach (var span in raw)
        {
            var start = span.Start;
            var end = span.End;
            while (start < end && text[start] is ' ' or '\t') start++;
            while (end > start && text[end - 1] is ' ' or '\t') end--;
            if (start < end && IsQuoteEdge(text[start])) start++;
            if (end > start && IsQuoteEdge(text[end - 1])) end--;
            if (start < end) cleaned.Add((start, end));
        }
        var intervals = PairedIntervals(text);
        var merged = new List<(int Start, int End)>();
        foreach (var (start, end) in cleaned)
        {
            if (merged.Count > 0)
            {
                var (previousStart, previousEnd) = merged[^1];
                var gap = previousEnd == start - 1 && text[previousEnd] == ' ';
                var inside = intervals.Any(pair => pair.Open < start && end <= pair.Close && pair.Open <= previousStart);
                if (gap && inside)
                {
                    merged[^1] = (previousStart, end);
                    continue;
                }
            }
            merged.Add((start, end));
        }
        return merged.Select(span => new TaskLogModelKeyword(span.Start, span.End - span.Start)).ToArray();

        void Flush()
        {
            if (activeStart >= 0 && activeEnd > activeStart)
                raw.Add((activeStart, activeEnd));
            activeStart = -1;
            activeEnd = -1;
        }
    }

    private static int ArgMaxTag(ReadOnlySpan<float> values)
    {
        var best = 0;
        for (var index = 0; index < values.Length; index++)
        {
            if (!float.IsFinite(values[index])) throw new InvalidDataException("Invalid model logit.");
            if (values[index] > values[best]) best = index;
        }
        return best;
    }

    private static bool IsQuoteEdge(char value) => value is '"' or '\'' or '“' or '”' or '「' or '」' or '『' or '』' or '`';

    private static List<(int Open, int Close)> PairedIntervals(string text)
    {
        var result = new List<(int Open, int Close)>();
        foreach (var (open, close) in new[] { ('[', ']'), ('“', '”'), ('「', '」'), ('『', '』'), ('(', ')'), ('（', '）') })
        {
            var stack = new Stack<int>();
            for (var index = 0; index < text.Length; index++)
            {
                if (text[index] == open) stack.Push(index);
                else if (text[index] == close && stack.Count > 0) result.Add((stack.Pop(), index));
            }
        }
        var quotes = new List<int>();
        for (var index = 0; index < text.Length; index++)
            if (text[index] == '"') quotes.Add(index);
        for (var index = 0; index + 1 < quotes.Count; index += 2)
            result.Add((quotes[index], quotes[index + 1]));
        return result;
    }
}
