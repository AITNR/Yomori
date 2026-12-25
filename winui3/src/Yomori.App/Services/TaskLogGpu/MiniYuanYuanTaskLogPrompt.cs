using System.Buffers;
using System.Text;
using Yomori.Models;

namespace Yomori.Services;

internal sealed record TaskLogTokenizedText(int[] Ids, int[] Starts, int[] Lengths)
{
    internal int Count => Ids.Length;
}

/// <summary>
/// Deterministic longest-match tokenizer from MiniYuanYuan's 8302-token vocabulary.
/// It mirrors the Python training tokenizer, including whitespace mapping and
/// UTF-16 source spans used to verify keyword substrings.
/// </summary>
internal sealed class TaskLogMiniYuanYuanTokenizer
{
    private const int MaxTokens = 1_000_000;
    private const int MaxTokenBytes = 4096;
    private readonly Dictionary<string, int> _vocabulary = new(StringComparer.Ordinal);
    private readonly int _maxCodePoints;
    private readonly int _unk;
    private readonly int _space;
    private readonly int _newline;

    internal TaskLogMiniYuanYuanTokenizer(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length < 20 || stream.Length > 16 * 1024 * 1024)
            throw new InvalidDataException("MiniYuanYuan vocabulary size is invalid.");
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        if (!reader.ReadBytes(8).AsSpan().SequenceEqual("MYVOCAB1"u8))
            throw new InvalidDataException("MiniYuanYuan vocabulary header is invalid.");
        var version = reader.ReadUInt32();
        var count = reader.ReadUInt32();
        var maximumBytes = reader.ReadUInt32();
        if (version != 1 || count is 0 or > MaxTokens || maximumBytes is 0 or > MaxTokenBytes)
            throw new InvalidDataException("MiniYuanYuan vocabulary header is unsupported.");

        var flags = new byte[count];
        var tokenCodePoints = new int[count];
        for (var id = 0; id < count; id++)
        {
            var length = reader.ReadUInt16();
            var bytes = reader.ReadBytes(length);
            if (bytes.Length != length)
                throw new InvalidDataException("MiniYuanYuan vocabulary token is truncated.");
            var token = Encoding.UTF8.GetString(bytes);
            if (!_vocabulary.TryAdd(token, (int)id))
                throw new InvalidDataException("MiniYuanYuan vocabulary contains a duplicate token.");
            foreach (var _ in token.EnumerateRunes()) tokenCodePoints[id]++;
        }
        if (stream.Length - stream.Position != count)
            throw new InvalidDataException("MiniYuanYuan vocabulary flags are truncated.");
        if (reader.Read(flags, 0, flags.Length) != flags.Length)
            throw new InvalidDataException("MiniYuanYuan vocabulary flags are truncated.");
        var maximumCodePoints = 0;
        for (var id = 0; id < count; id++)
        {
            if (flags[id] != 0) continue;
            maximumCodePoints = Math.Max(maximumCodePoints, tokenCodePoints[id]);
        }
        if (maximumCodePoints == 0)
            throw new InvalidDataException("MiniYuanYuan vocabulary has no regular tokens.");
        _maxCodePoints = maximumCodePoints;
        _unk = Required("<unk>");
        _space = Required("<space>");
        _newline = Required("<newline>");
    }

    internal TaskLogTokenizedText Encode(string text)
    {
        var ids = new List<int>(text.Length);
        var starts = new List<int>(text.Length);
        var lengths = new List<int>(text.Length);
        var ends = new List<int>(_maxCodePoints);
        var index = 0;
        while (index < text.Length)
        {
            var c = text[index];
            if (c is ' ' or '\t')
            {
                Add(_space, index, 1);
                index++;
                continue;
            }
            if (c == '\n')
            {
                Add(_newline, index, 1);
                index++;
                continue;
            }

            ends.Clear();
            var cursor = index;
            while (cursor < text.Length && ends.Count < _maxCodePoints)
            {
                cursor += Utf16Length(text, cursor);
                ends.Add(cursor);
            }
            var matched = false;
            for (var candidate = ends.Count - 1; candidate >= 0; candidate--)
            {
                var end = ends[candidate];
                if (!_vocabulary.TryGetValue(text.Substring(index, end - index), out var id)) continue;
                Add(id, index, end - index);
                index = end;
                matched = true;
                break;
            }
            if (matched) continue;
            var unknownLength = Utf16Length(text, index);
            Add(_unk, index, unknownLength);
            index += unknownLength;
        }
        return new TaskLogTokenizedText(ids.ToArray(), starts.ToArray(), lengths.ToArray());

        void Add(int id, int start, int length)
        {
            ids.Add(id);
            starts.Add(start);
            lengths.Add(length);
        }
    }

    private int Required(string token) =>
        _vocabulary.TryGetValue(token, out var id)
            ? id
            : throw new InvalidDataException($"MiniYuanYuan vocabulary is missing {token}.");

    private static int Utf16Length(string text, int index)
    {
        var status = Rune.DecodeFromUtf16(text.AsSpan(index), out _, out var consumed);
        return status == OperationStatus.Done && consumed > 0 ? consumed : 1;
    }
}

internal sealed record TaskLogMiniYuanYuanPromptEncoded(
    int[] Tokens,
    int CurrentOffset,
    TaskLogModelKeyword[] CurrentSpans);

internal sealed class TaskLogMiniYuanYuanPrompt
{
    internal const int MaxTokens = 768;
    private const string Instruction =
        "游戏日志分类：识别整脚本和小任务的开始或结束，并抽取当前日志中的关键词。";
    private readonly TaskLogMiniYuanYuanTokenizer _tokenizer;

    internal TaskLogMiniYuanYuanPrompt(string directory)
    {
        _tokenizer = new TaskLogMiniYuanYuanTokenizer(Path.Combine(directory, "miniyuanyuan-vocab.bin"));
    }

    internal TaskLogMiniYuanYuanPromptEncoded Encode(TaskLogModelInput input)
    {
        var current = _tokenizer.Encode(input.Text ?? string.Empty);
        var currentCount = Math.Min(current.Count, MaxTokens);
        if (currentCount == 0)
            throw new InvalidDataException("MiniYuanYuan input has no current log tokens.");

        var prefix = _tokenizer.Encode(Prefix(input));
        var budget = MaxTokens - currentCount;
        var prefixSkip = Math.Max(0, prefix.Count - budget);
        var prefixCount = prefix.Count - prefixSkip;
        var tokens = new int[prefixCount + currentCount];
        Array.Copy(prefix.Ids, prefixSkip, tokens, 0, prefixCount);
        Array.Copy(current.Ids, 0, tokens, prefixCount, currentCount);
        var spans = new TaskLogModelKeyword[currentCount];
        for (var index = 0; index < currentCount; index++)
            spans[index] = new(current.Starts[index], current.Lengths[index]);
        return new(tokens, prefixCount, spans);
    }

    private static string Prefix(TaskLogModelInput input)
    {
        var lines = new List<string>
        {
            Instruction,
            "任务：" + (input.Task ?? string.Empty).Replace("\n", " "),
            "上下文：",
        };
        foreach (var item in input.Context.TakeLast(4))
            lines.Add((item ?? string.Empty).Replace("\n", " "));
        var docMode = (input.DocMode ?? string.Empty).Replace("\n", " ").Trim();
        if (docMode.Length > 0)
            lines.Add("文档结构：" + docMode);
        lines.Add("当前日志：");
        return string.Join("\n", lines) + "\n";
    }
}
