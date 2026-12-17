using System.Text;
using System.Text.Json;

namespace Yomori.Services;

/// <summary>
/// Lossless, deliberately conservative surface for scalar settings in line-oriented formats.
/// Complex containers, expressions, YAML tags/anchors, multiline scalars, and ambiguous keys are not editable.
/// </summary>
internal static class ScriptSettingLines
{
    internal static List<ScriptSettingField> Read(string text, string extension, int max)
    {
        var yaml = extension is ".yaml" or ".yml";
        var toml = extension == ".toml";
        var records = new List<ScriptSettingField>();
        var sections = new List<(int Indent, string Name)>();
        var identities = new HashSet<string>(StringComparer.Ordinal);
        var duplicates = new HashSet<string>(StringComparer.Ordinal);
        var sequenceCounters = new Dictionary<string, int>(StringComparer.Ordinal);
        var yamlKeys = new HashSet<string>(StringComparer.Ordinal);
        var ambiguous = new HashSet<string>(StringComparer.Ordinal);
        var startedDocument = false;
        var offset = 0;
        var blockedIndent = -1;
        var unsupportedTable = false;
        string? terminator = null;

        foreach (var physical in text.Split('\n'))
        {
            var line = physical.TrimEnd('\r');
            var lineStart = offset;
            offset += Encoding.UTF8.GetByteCount(physical) + 1;
            if (terminator is not null)
            {
                if (line.Contains(terminator, StringComparison.Ordinal)) terminator = null;
                continue;
            }
            var body = line.TrimStart();
            if (body.Length == 0 || body[0] is '#' or ';') continue;
            var indent = line.Length - body.Length;
            if (line.Length > 8192 || (yaml && line.AsSpan(0, indent).Contains('\t'))) continue;
            if (blockedIndent >= 0)
            {
                if (indent > blockedIndent) continue;
                blockedIndent = -1;
            }
            if (yaml && body is ("---" or "..."))
            {
                if (startedDocument || body == "...") break; // Do not conflate two independent documents.
                startedDocument = true;
                continue;
            }
            startedDocument = true;
            if (!yaml && body.StartsWith('['))
            {
                sections.Clear();
                unsupportedTable = body.StartsWith("[[", StringComparison.Ordinal);
                if (!unsupportedTable && body.IndexOf(']') is var close && close > 1)
                {
                    var section = body[1..close].Trim();
                    if (SafeName(section)) sections.Add((0, section));
                    else unsupportedTable = true;
                }
                else unsupportedTable = true;
                continue;
            }
            if (unsupportedTable) continue;
            var sequence = yaml && (body == "-" || body.StartsWith("- ", StringComparison.Ordinal));
            if (yaml)
            {
                while (sections.Count > 0 && (sequence ? sections[^1].Indent > indent : sections[^1].Indent >= indent))
                    sections.RemoveAt(sections.Count - 1);
                if (sequence)
                {
                    var identity = ScriptSettingDocument.Pointer(sections.Select(x => x.Name).Append(indent.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                    var ordinal = sequenceCounters.GetValueOrDefault(identity) + 1;
                    sequenceCounters[identity] = ordinal;
                    sections.Add((indent + 1, $"[{ordinal}]"));
                    indent++;
                    var partStart = indent;
                    while (partStart < line.Length && line[partStart] == ' ') partStart++;
                    body = line[partStart..];
                    indent = partStart;
                    if (body.Length == 0 || body[0] == '#') continue;
                }
                if (body[0] is '?' or '&' or '*' or '!' or '%' or '{' or '[')
                {
                    blockedIndent = indent;
                    continue;
                }
            }
            if (yaml && body[0] is ('\'' or '"') && !sequence) continue; // Complex YAML keys are not edited.
            var splitter = yaml ? body.IndexOf(':') : body.IndexOf('=');
            var scalarSequence = sequence && (splitter < 0 || (splitter + 1 < body.Length && !char.IsWhiteSpace(body[splitter + 1])));
            if (!scalarSequence && (splitter <= 0 || yaml && splitter + 1 < body.Length && !char.IsWhiteSpace(body[splitter + 1])))
                continue;
            var name = scalarSequence ? "值" : body[..splitter].Trim();
            if (!SafeName(name))
            {
                if (yaml) blockedIndent = indent;
                continue;
            }
            if (yaml)
            {
                var key = ScriptSettingDocument.Pointer(sections.Select(s => s.Name).Append(name));
                if (!yamlKeys.Add(key)) ambiguous.Add(key);
            }
            var valueColumn = scalarSequence ? indent : indent + splitter + 1;
            while (valueColumn < line.Length && char.IsWhiteSpace(line[valueColumn])) valueColumn++;
            if (valueColumn == line.Length || line[valueColumn] is '#' or ';')
            {
                if (yaml) sections.Add((indent, name));
                continue;
            }
            var raw = line[valueColumn..];
            if (toml && (raw.StartsWith("\"\"\"", StringComparison.Ordinal) || raw.StartsWith("'''", StringComparison.Ordinal)))
            {
                if (!raw.AsSpan(3).Contains(raw.AsSpan(0, 3), StringComparison.Ordinal)) terminator = raw[..3];
                continue;
            }
            if (raw[0] is '{' or '[' or '|' or '>' or '&' or '*' or '!' or '@')
            {
                if (yaml) blockedIndent = indent;
                continue;
            }
            if (ScriptSettingDocument.Protected(name) || sections.Any(s => ScriptSettingDocument.Protected(s.Name)))
            {
                if (yaml) blockedIndent = indent;
                continue;
            }
            var scalar = SplitScalar(raw, yaml, toml);
            if (scalar is not { } part) continue;
            var (length, value, kind, storage) = part;
            if (!ScriptSettingDocument.Displayable(value)) continue;
            var path = sections.Select(s => s.Name).Append(name).ToArray();
            var field = ScriptSettingDocument.Field(path, kind, storage, value,
                lineStart + Encoding.UTF8.GetByteCount(line.AsSpan(0, valueColumn)),
                Encoding.UTF8.GetByteCount(raw.AsSpan(0, length)));
            if (!identities.Add(field.Id)) duplicates.Add(field.Id);
            if (records.Count < max) records.Add(field);
        }
        if (duplicates.Count != 0 || ambiguous.Count != 0)
            records.RemoveAll(field => duplicates.Contains(field.Id) || AmbiguousPath(field));
        bool AmbiguousPath(ScriptSettingField field)
        {
            for (var n = field.Path.Length; n > 0; n--)
                if (ambiguous.Contains(ScriptSettingDocument.Pointer(field.Path.AsSpan(0, n).ToArray()))) return true;
            return false;
        }
        return records;
    }

    private static bool SafeName(string value) => value.Length is > 0 and <= 180
        && value != "<<" && value.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.' or ' ' or '/' or '(' or ')');

    private static (int Length, string Value, ScriptSettingKind Kind, ScriptSettingStorage Storage)? SplitScalar(
        string raw, bool yaml, bool toml)
    {
        if (raw[0] == '"' || raw[0] == '\'')
        {
            var quote = raw[0];
            for (var i = 1; i < raw.Length; i++)
            {
                if (quote == '"' && raw[i] == '\\') { i++; continue; }
                if (raw[i] != quote) continue;
                if (quote == '\'' && yaml && i + 1 < raw.Length && raw[i + 1] == '\'') { i++; continue; }
                var after = raw.AsSpan(i + 1).TrimStart();
                if (!after.IsEmpty && after[0] != '#' && (yaml || toml || after[0] != ';')) return null;
                string? value;
                if (quote == '\'')
                {
                    value = raw[1..i];
                    if (yaml) value = value.Replace("''", "'", StringComparison.Ordinal);
                }
                else
                {
                    try { value = JsonSerializer.Deserialize<string>(raw[..(i + 1)]); }
                    catch (JsonException)
                    {
                        if (FailureLog.HandledRouteTraceEnabled)
                            FailureLog.Write("catch-route.normal.script-settings.yaml-escaped-scalar-skipped", handledRoute: true);
                        return null;
                    }
                }
                return value is null ? null : (i + 1, value, ScriptSettingKind.Text, ScriptSettingStorage.Quoted);
            }
            return null;
        }
        var end = raw.Length;
        for (var i = 0; i < raw.Length; i++)
        {
            if (i != 0 && (raw[i] == '#' || (!yaml && !toml && raw[i] == ';'))
                && (!yaml && !toml || char.IsWhiteSpace(raw[i - 1])))
            {
                end = i;
                break;
            }
        }
        var valueRaw = raw[..end].TrimEnd();
        if (valueRaw.Length == 0 || valueRaw.EndsWith('\\') || valueRaw is "null" or "~") return null;
        if (valueRaw is "true" or "false" || yaml && (valueRaw.Equals("true", StringComparison.OrdinalIgnoreCase) ||
            valueRaw.Equals("false", StringComparison.OrdinalIgnoreCase)))
            return (valueRaw.Length, valueRaw.ToLowerInvariant(), ScriptSettingKind.Boolean, ScriptSettingStorage.Literal);
        if (ScriptSettingDocument.TryJsonNumber(valueRaw))
        {
            var kind = valueRaw.Contains('.') || valueRaw.Contains('e', StringComparison.OrdinalIgnoreCase)
                ? ScriptSettingKind.Number : ScriptSettingKind.Integer;
            return (valueRaw.Length, valueRaw, kind, ScriptSettingStorage.Literal);
        }
        // Bare TOML scalars are typed timestamps, special numbers, etc. Don't turn them into strings.
        // YAML 1.1 bool/null/date spellings likewise must not accidentally become a different type.
        if (toml || (yaml && (valueRaw.Contains(": ", StringComparison.Ordinal) || valueRaw[0] is '%' or '\x60'
            || char.IsDigit(valueRaw[0]) || valueRaw[0] is '+' or '-' || valueRaw.ToLowerInvariant() is
                "yes" or "no" or "on" or "off" or "true" or "false" or "null" or ".inf" or ".nan"))) return null;
        return (valueRaw.Length, valueRaw, ScriptSettingKind.Text, yaml ? ScriptSettingStorage.Quoted : ScriptSettingStorage.Literal);
    }
}
