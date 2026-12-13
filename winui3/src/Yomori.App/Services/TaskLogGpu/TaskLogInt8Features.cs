using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Yomori.Services;

/// <summary>Port of the released message_view.py, features.py and wording.py feature ordering.</summary>
internal static partial class TaskLogInt8Features
{
    internal const int Slots = 384;
    private const uint Buckets = 16_384;
    private const string PythonWord = @"[\p{L}\p{N}_]";
    private static readonly uint[] Crc = BuildCrc();
    private static readonly Lazy<Dictionary<int, string>> Folds = new(ReadCasefold);
    private static readonly Regex Ansi = new(@"\x1b\[[0-?]*[ -/]*[@-~]");
    private static readonly Regex Transport = new(@"^\[?(?:[\w.-]+ )?\d{4}-\d\d-\d\d[ T]\d\d:\d\d:\d\d[,.]\d+\]?\s*(?:\|\s*|\[)?(trace|debug|info|warn(?:ing)?|error|critical)\b(?:\]|\s*\|)?\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Redacted = new(@"^(?:\[(?:[a-z0-9.-]{1,32}\s+)?<time>\]|<time>)\s*(?:\[|\|\s*)?(trace|debug|trc|dbg|info|inf|warn(?:ing)?|wrn|error|err|critical)\b(?:\]|\s*\|)?\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Head = new(@"^\[[a-z0-9.-]+\]\s*|^<[a-z0-9_.-]+>\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly (string, string)[] Pairs =
    [
        ("done","scope"), ("done","affirmative"), ("done","substep"), ("done","technical"),
        ("done","waiting"), ("done","init"), ("done","cancel"), ("failed","terminal"),
        ("failed","technical"), ("failed","retry"), ("failed","activity"), ("start","waiting"),
        ("action","observed"), ("action","affirmative"), ("action","activity"), ("action","technical"),
    ];
    private static readonly (string, string)[] Cross =
    [
        ("action","done"), ("affirmative","done"), ("failed","done"), ("cancel","done"),
        ("start","action"), ("retry","action"), ("activity","failed"), ("technical","failed"), ("failed","terminal"),
    ];
    private static readonly HashSet<string> Named = ["done", "start", "failed", "affirmative", "cancel", "action"];
    private static readonly HashSet<string> Temporal = ["action", "affirmative", "cancel", "done", "failed", "retry", "scope", "start", "technical", "terminal", "waiting"];

    internal static uint[] Encode(TaskLogModelInput input)
    {
        var row = TaskLogModelInputView.Normalize(input);
        var (body, level) = StripTransport(row.Text);
        var history = row.Context.Select(StripTransport).ToArray();
        var text = Normalize(body);
        var task = Normalize(row.Task);
        var previous = history.Select(item => Normalize(item.Text)).ToArray();
        var recentFirst = System.Linq.Enumerable.Reverse(previous);
        var scan = RegexScalars(text);
        var currentSignals = MatchSignals(scan);
        var current = new HashSet<string>(currentSignals, StringComparer.Ordinal);
        var prevSignals = recentFirst.Select(item => MatchSignals(RegexScalars(item))).ToArray();
        var recent = prevSignals.SelectMany(items => items).ToHashSet(StringComparer.Ordinal);

        var prefix = new List<uint>();
        foreach (var (name, pattern) in Rich)
            if (pattern.IsMatch(scan)) prefix.Add(Hash("body:" + name));
        if (level is "trace" or "debug") prefix.Add(Hash("transport-diagnostic"));
        if (level is "error" or "critical" or "warning" or "warn")
        {
            if (current.Contains("technical")) prefix.Add(Hash("transport-technical-error"));
            if (current.Contains("terminal")) prefix.Add(Hash("transport-terminal-error"));
        }
        if (level.Length > 0 && history.Any(item => item.Level.Length > 0)) prefix.Add(Hash("transport-continuous"));

        var named = row.Task.Length > 0 && text.Contains(task, StringComparison.Ordinal);
        var cues = new List<uint>();
        var used = new HashSet<uint>();
        void Cue(string key) { var code = Hash(key); if (used.Add(code)) cues.Add(code); }
        foreach (var signal in currentSignals) Cue("cue:" + signal);
        foreach (var (a, b) in Pairs) if (current.Contains(a) && current.Contains(b)) Cue($"cue:{a}+{b}");
        if (task.Length > 0 && named)
            foreach (var signal in currentSignals) if (Named.Contains(signal)) Cue("name:" + signal);
        foreach (var (a, b) in Cross) if (recent.Contains(a) && current.Contains(b)) Cue($"context:{a}>{b}");

        var positions = new List<uint>();
        for (var i = 0; i < prevSignals.Length; i++)
            foreach (var signal in prevSignals[i]) if (Temporal.Contains(signal)) positions.Add(Hash($"prior:{i + 1}:{signal}"));
        var taskIds = LineFeatures(task).Take(128);
        var packed = new uint[Slots * 3];
        Copy(prefix.Concat(cues).Concat(LineFeatures(text)), packed, 0);
        Copy(positions.Concat(recentFirst.SelectMany(item => LineFeatures(item).Take(96))), packed, Slots);
        Copy(named ? taskIds.Append(Hash("named-task-in-message")) : taskIds, packed, Slots * 2);
        return packed;
    }

    private static void Copy(IEnumerable<uint> values, uint[] target, int offset)
    {
        foreach (var item in values.Take(Slots)) target[offset++] = item;
    }

    private static (string Text, string Level) StripTransport(string text)
    {
        var match = Transport.Match(text);
        if (!match.Success) match = Redacted.Match(text);
        if (!match.Success) return (text, "");
        var level = match.Groups[1].Value.ToLowerInvariant() switch
        {
            "trc" => "trace", "dbg" => "debug", "inf" => "info", "wrn" => "warn", "err" => "error", var other => other,
        };
        return (Head.Replace(text[match.Length..], string.Empty, 1), level);
    }

    internal static string Normalize(string input)
    {
        var folded = new StringBuilder();
        foreach (var rune in Ansi.Replace(input, string.Empty).Normalize(NormalizationForm.FormKC).EnumerateRunes())
            folded.Append(Folds.Value.TryGetValue(rune.Value, out var fold) ? fold : rune.ToString());
        var codepoints = folded.ToString().EnumerateRunes().Take(420).ToArray();
        var builder = new StringBuilder(codepoints.Length);
        var pendingSpace = false;
        for (var i = 0; i < codepoints.Length;)
        {
            if (Space(codepoints[i])) { pendingSpace = builder.Length > 0; i++; continue; }
            if (pendingSpace) { builder.Append(' '); pendingSpace = false; }
            if (!Rune.IsDigit(codepoints[i])) { builder.Append(codepoints[i++].ToString()); continue; }
            var start = i;
            var nonzero = false;
            while (i < codepoints.Length && Rune.IsDigit(codepoints[i]))
            {
                if (i - start < 16 && Rune.GetNumericValue(codepoints[i]) != 0) nonzero = true;
                i++;
            }
            builder.Append(nonzero ? '#' : '0');
        }
        return builder.ToString();
    }

    private static bool Space(Rune rune) => Rune.IsWhiteSpace(rune) || rune.Value is >= 0x1c and <= 0x1f;
    private static bool AsciiWord(Rune rune) => rune.Value is >= 'a' and <= 'z' or '_';
    private static bool AsciiDigit(Rune rune) => rune.Value is >= '0' and <= '9';
    private static IEnumerable<uint> LineFeatures(string text)
    {
        if (text.Length == 0) yield break;
        var runes = text.EnumerateRunes().ToArray();
        var pieces = new List<string>();
        var seen = new HashSet<uint>();
        uint Unique(string key) { var value = Hash(key); return seen.Add(value) ? value : 0; }
        for (var i = 0; i < runes.Length;)
        {
            var start = i++;
            var first = runes[start];
            // features.py WORDS: [a-z_][a-z_0-9.-]* | \d+ | [^\W\d_].
            // Punctuation still contributes to the prefix, suffix and character grams below.
            if (AsciiWord(first))
            {
                while (i < runes.Length && (AsciiWord(runes[i]) || AsciiDigit(runes[i]) || runes[i].Value is '.' or '-')) i++;
            }
            else if (Rune.IsDigit(first))
            {
                while (i < runes.Length && Rune.IsDigit(runes[i])) i++;
            }
            else if (!Rune.IsLetterOrDigit(first) && !Rune.IsNumber(first)) continue;
            var piece = Slice(runes, start, i - start);
            pieces.Add(piece);
            if (Unique("w:" + piece) is var word && word != 0) yield return word;
        }
        foreach (var length in new[] { 3, 6, 12, 24 })
            if (Unique("p:" + Slice(runes, 0, Math.Min(length, runes.Length))) is var prefix && prefix != 0) yield return prefix;
        foreach (var length in new[] { 3, 6, 12 })
        {
            var n = Math.Min(length, runes.Length);
            if (Unique("s:" + Slice(runes, runes.Length - n, n)) is var suffix && suffix != 0) yield return suffix;
        }
        for (var n = 2; n <= 4; n++)
            for (var i = 0; i <= runes.Length - n; i++)
            {
                var any = false;
                for (var j = i; j < i + n; j++) any |= !Space(runes[j]);
                if (any && Unique("c:" + Slice(runes, i, n)) is var gram && gram != 0) yield return gram;
            }
        for (var i = 1; i < pieces.Count; i++)
            if (Unique($"b:{pieces[i - 1]} {pieces[i]}") is var adjacent && adjacent != 0) yield return adjacent;
    }

    private static string Slice(Rune[] runes, int start, int length)
    {
        var text = new StringBuilder(length);
        for (var i = start; i < start + length; i++) text.Append(runes[i].ToString());
        return text.ToString();
    }

    private static uint Hash(string text)
    {
        var value = uint.MaxValue;
        foreach (var b in Encoding.UTF8.GetBytes(text)) value = Crc[(value ^ b) & 255] ^ (value >> 8);
        return 1 + ((~value) % (Buckets - 1));
    }

    private static uint[] BuildCrc()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            var c = i;
            for (var bit = 0; bit < 8; bit++) c = ((c & 1) != 0 ? 0xedb88320u : 0) ^ (c >> 1);
            table[i] = c;
        }
        return table;
    }

    private static Dictionary<int, string> ReadCasefold()
    {
        using var stream = typeof(TaskLogInt8Features).Assembly.GetManifestResourceStream("Yomori.TaskLogCasefold15.1")
            ?? throw new InvalidOperationException("Missing Unicode casefold data.");
        using var reader = new StreamReader(stream);
        var table = new Dictionary<int, string>();
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0 || line[0] == '#') continue;
            var fields = line.Split(';');
            var folded = string.Concat(fields[1].Split(',').Select(cp => char.ConvertFromUtf32(Convert.ToInt32(cp, 16))));
            table.Add(Convert.ToInt32(fields[0], 16), folded);
        }
        return table;
    }

    private static string RegexScalars(string text)
    {
        if (!text.Any(char.IsSurrogate)) return text;
        var mapped = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
            mapped.Append(rune.IsBmp ? (char)rune.Value : Rune.IsLetter(rune) ? '文' : Rune.IsNumber(rune) ? 'Ⅶ' : '~');
        return mapped.ToString();
    }

    private static string[] MatchSignals(string scan) => Signals.Where(item => item.Pattern.IsMatch(scan)).Select(item => item.Name).ToArray();
    private static Regex Pattern(string source) => new(source
        .Replace(@"[_\w]", PythonWord, StringComparison.Ordinal)
        .Replace(@"\w", PythonWord, StringComparison.Ordinal)
        .Replace(@"\b", $"(?:(?<!{PythonWord})(?={PythonWord})|(?<={PythonWord})(?!{PythonWord}))", StringComparison.Ordinal),
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
}
