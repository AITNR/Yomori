using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Yomori.Services;

/// <summary>MiniMind3 V27 uses GPT-2 byte-level BPE. The GGUF runtime uses a different digit splitter.</summary>
internal sealed class TaskLogTokenizer
{
    private static readonly Regex Pieces = new(@"'s|'t|'re|'ve|'m|'ll|'d| ?\p{L}+| ?\p{N}+| ?[^\s\p{L}\p{N}]+|\s+(?!\S)|\s+", RegexOptions.Compiled);
    private static readonly char[] ByteSymbols = CreateByteSymbols();
    private readonly Dictionary<string, int> _vocab;
    private readonly Dictionary<(string, string), int> _ranks = new();
    private readonly Dictionary<string, int> _added;
    private readonly Regex _addedPattern;

    public TaskLogTokenizer(Stream stream)
    {
        using var document = JsonDocument.Parse(stream);
        var model = document.RootElement.GetProperty("model");
        _vocab = model.GetProperty("vocab").EnumerateObject()
            .ToDictionary(item => item.Name, item => item.Value.GetInt32(), StringComparer.Ordinal);
        foreach (var pair in model.GetProperty("merges").EnumerateArray())
            _ranks.Add((pair[0].GetString()!, pair[1].GetString()!), _ranks.Count);
        _added = document.RootElement.GetProperty("added_tokens").EnumerateArray().ToDictionary(
            item => item.GetProperty("content").GetString()!, item => item.GetProperty("id").GetInt32(), StringComparer.Ordinal);
        _addedPattern = new Regex(string.Join("|", _added.Keys.OrderByDescending(text => text.Length).Select(Regex.Escape)));
    }

    public int[] Encode(string text)
    {
        var output = new List<int>();
        var previous = 0;
        foreach (Match match in _addedPattern.Matches(text))
        {
            EncodePlain(text[previous..match.Index], output);
            output.Add(_added[match.Value]);
            previous = match.Index + match.Length;
        }
        EncodePlain(text[previous..], output);
        return output.ToArray();
    }

    private void EncodePlain(string text, List<int> output)
    {
        foreach (Match piece in Pieces.Matches(text))
        {
            var symbols = Encoding.UTF8.GetBytes(piece.Value).Select(value => ByteSymbols[value].ToString()).ToList();
            while (symbols.Count > 1)
            {
                var rank = int.MaxValue;
                var best = -1;
                for (var i = 1; i < symbols.Count; i++)
                {
                    if (!_ranks.TryGetValue((symbols[i - 1], symbols[i]), out var candidate) || candidate >= rank) continue;
                    rank = candidate;
                    best = i;
                }
                if (best < 0) break;
                symbols[best - 1] += symbols[best];
                symbols.RemoveAt(best);
            }
            foreach (var symbol in symbols) output.Add(_vocab[symbol]);
        }
    }

    private static char[] CreateByteSymbols()
    {
        var symbols = new char[256];
        var extra = 256;
        for (var i = 0; i < symbols.Length; i++)
            symbols[i] = (char)(i is >= 33 and <= 126 or >= 161 and <= 172 or >= 174 and <= 255 ? i : extra++);
        return symbols;
    }
}
