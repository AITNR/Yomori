using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Yomori.Services;

internal enum ScriptSettingKind { Text, Boolean, Integer, Number, MultiChoice }
internal enum ScriptSettingStorage { Json, Quoted, Literal }
internal sealed record ScriptSettingChoice(string Value, string Label);
internal sealed record ScriptSettingMirror(int Offset, int Length, IReadOnlyDictionary<string, string> Tokens);
internal sealed record ScriptSettingInsertion(int Offset, bool Comma, string Key, string? Parent = null)
{
    public string[]? Parents { get; init; }
    public IReadOnlyList<(string[] Path, string Token)>? Metadata { get; init; }
}
internal sealed record ScriptSettingCondition(string FieldId, string[] Values, bool Multiple);
internal sealed record ScriptSettingJsonObject(int Offset, bool HasProperties);
internal sealed record ScriptSettingJsonSpan(int Offset, int Length);
internal sealed record ScriptSettingWriteEffect(int Offset, int Length, string Token, ScriptSettingInsertion? Insertion = null);

internal sealed record ScriptSettingField(string Id, string[] Path, string Group, string Label, string Value,
    ScriptSettingKind Kind, ScriptSettingStorage Storage, int Offset, int Length)
{
    public IReadOnlyList<ScriptSettingChoice>? Choices { get; init; }
    public string? Description { get; init; }
    public Func<string, bool>? Verify { get; init; }
    public string? TrueValue { get; init; }
    public string? FalseValue { get; init; }
    public IReadOnlyList<ScriptSettingMirror>? Mirrors { get; init; }
    public ScriptSettingInsertion? Insertion { get; init; }
    public IReadOnlyList<ScriptSettingCondition>? Requires { get; init; }
    public Func<string, IEnumerable<ScriptSettingWriteEffect>>? WriteEffects { get; init; }
}

internal sealed class ScriptSettingDocument
{
    internal const int MaxBytes = 2 * 1024 * 1024;
    internal const int MaxTextLength = 4096;
    private const int MaxFields = 8192;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly UnicodeEncoding Utf16Le = new(false, true, true);
    private static readonly UnicodeEncoding Utf16Be = new(true, true, true);
    private static readonly Regex JsonNumber = new(@"\A-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly JsonSerializerOptions TextOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    internal static readonly JsonDocumentOptions JsonOptions = new()
    {
        AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 48,
    };
    private static readonly string[] PrivateNames =
    [
        "password", "passwd", "pwd", "passphrase", "cookie", "credential", "token", "secret", "apikey", "accesskey",
        "authkey", "authorization", "authentication", "privatekey", "webhook", "sentrydsn", "telemetry", "entitlement",
        "deviceidentifier", "encrypted", "cdk", "身份证", "密码", "口令", "令牌", "凭据", "密钥", "账户", "账号", "邮箱", "手机号",
    ];
    private static readonly string[] NonSettingNames =
    [
        "command", "commandline", "executable", "exec", "execpath", "childexec", "childargs", "shell", "hooks", "pretask",
        "pipelineoverride", "scriptcode", "registry", "environmentvariables", "environmentvars", "setupcommands", "entry",
    ];

    private readonly Encoding _encoding;
    private readonly byte[] _preamble;
    private readonly byte[] _utf8;
    private readonly bool _json;
    internal byte[] Digest { get; }
    internal string Text => Utf8.GetString(_utf8);
    internal IReadOnlyList<ScriptSettingField> Fields { get; }
    internal bool Truncated { get; }
    internal bool IsJson => _json;
    internal Dictionary<string, ScriptSettingJsonObject> JsonObjects { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, ScriptSettingJsonSpan> JsonSpans { get; } = new(StringComparer.Ordinal);
    private readonly bool _captureTokenSpans;

    private ScriptSettingDocument(byte[] data, string extension, bool captureTokenSpans)
    {
        _captureTokenSpans = captureTokenSpans;
        if (data.Length is 0 or > MaxBytes) throw new InvalidDataException("配置文件大小超出上限，或文件为空。");
        if (data.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) { _encoding = Utf8; _preamble = [0xef, 0xbb, 0xbf]; }
        else if (data.AsSpan().StartsWith(new byte[] { 0xff, 0xfe })) { _encoding = Utf16Le; _preamble = [0xff, 0xfe]; }
        else if (data.AsSpan().StartsWith(new byte[] { 0xfe, 0xff })) { _encoding = Utf16Be; _preamble = [0xfe, 0xff]; }
        else { _encoding = Utf8; _preamble = []; }
        var text = _encoding.GetString(data.AsSpan(_preamble.Length));
        if (text.Contains('\0')) throw new InvalidDataException("配置文件含非文本数据。");
        _utf8 = !_encoding.Equals(Utf8) || _preamble.Length != 0 ? Utf8.GetBytes(text) : data;
        Digest = SHA256.HashData(data);
        _json = extension is ".json" or ".jsonc";
        List<ScriptSettingField> fields = _json
            ? ReadJsonFields(_utf8)
            : ScriptSettingLines.Read(text, extension, MaxFields + 1);
        Truncated = fields.Count > MaxFields;
        Fields = fields.Take(MaxFields).ToArray();
    }

    internal static ScriptSettingDocument Parse(byte[] data, string extension, bool captureTokenSpans = false)
    {
        extension = extension.ToLowerInvariant();
        if (!Supports(extension)) throw new InvalidDataException("不支持此配置格式。");
        return new ScriptSettingDocument(data, extension, captureTokenSpans);
    }

    internal static bool Supports(string extension) => extension.ToLowerInvariant() is
        ".json" or ".jsonc" or ".yaml" or ".yml" or ".ini" or ".toml" or ".cfg" or ".properties";

    internal static bool Protected(string key)
    {
        var clean = string.Concat(key.Where(char.IsLetterOrDigit)).ToLowerInvariant();
        return PrivateNames.Any(clean.Contains) || NonSettingNames.Contains(clean, StringComparer.Ordinal)
            || clean is "auth" or "authorization" or "passwords" or "email" or "account" or "userid" or "skd";
    }

    internal static bool Displayable(string value) => value.Length <= MaxTextLength && !value.Any(char.IsControl)
        && !value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
        && !value.StartsWith("-----BEGIN ", StringComparison.Ordinal)
        && !(value.Contains("://", StringComparison.Ordinal) && (value.Contains('?') || value.Contains('@')))
        && !(value.StartsWith("eyJ", StringComparison.Ordinal) && value.Count(c => c == '.') == 2);

    internal static string Pointer(IEnumerable<string> path) => "/" + string.Join("/", path.Select(s =>
        s.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal)));

    internal static ScriptSettingField Field(string[] path, ScriptSettingKind kind, ScriptSettingStorage storage,
        string value, int offset, int length)
    {
        return new(Pointer(path), path,
            path.Length > 1 ? string.Join(" › ", path[..^1]) : "常规",
            path[^1], value, kind, storage, offset, length);
    }

    internal byte[] Apply(IReadOnlyList<ScriptSettingField> fields, IReadOnlyDictionary<string, string> edits)
    {
        var remaining = edits.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        var patch = new List<(int Offset, int Length, string Token)>();
        var insertions = new Dictionary<int, (bool Comma, InsertObject Object)>();
        foreach (var field in fields)
        {
            if (!remaining.Remove(field.Id, out var value) || value == field.Value) continue;
            var token = Encode(field, value);
            AddPatch(field.Offset, field.Length, token, field.Insertion);
            foreach (var effect in field.WriteEffects?.Invoke(value) ?? [])
                AddPatch(effect.Offset, effect.Length, effect.Token, effect.Insertion);
            foreach (var mirror in field.Mirrors ?? [])
            {
                if (!mirror.Tokens.TryGetValue(value, out var mirrored))
                    throw new InvalidDataException("此选项需要用脚本自身的界面保存。");
                patch.Add((mirror.Offset, mirror.Length, mirrored));
            }
        }
        void AddPatch(int offset, int length, string token, ScriptSettingInsertion? insertion)
        {
            if (insertion is null)
            {
                patch.Add((offset, length, token));
                return;
            }
            if (!insertions.TryGetValue(insertion.Offset, out var entries))
                insertions.Add(insertion.Offset, entries = (insertion.Comma, new InsertObject()));
            string[] path = insertion.Parents is { } branch ? [.. branch, insertion.Key] :
                insertion.Parent is { } parent ? [parent, insertion.Key] : [insertion.Key];
            entries.Object.Add(path, token);
            foreach (var meta in insertion.Metadata ?? []) entries.Object.Add(meta.Path, meta.Token);
        }

        if (remaining.Count != 0) throw new InvalidDataException("配置项目已变化，请重新读取后再试。");
        foreach (var (offset, (comma, added)) in insertions)
            patch.Add((offset, 0, added.Content() + (comma ? "," : "")));
        if (patch.Count == 0) throw new InvalidDataException("没有要保存的修改。");
        using var output = new MemoryStream(_utf8.Length);
        var previous = 0;
        foreach (var (offset, length, token) in patch.OrderBy(p => p.Offset).ThenBy(p => p.Length))
        {
            if (offset < previous || offset + length > _utf8.Length)
                throw new InvalidDataException("选项位置已改变，请重新读取后再试。");
            output.Write(_utf8, previous, offset - previous);
            output.Write(Utf8.GetBytes(token));
            previous = offset + length;
        }
        output.Write(_utf8, previous, _utf8.Length - previous);
        var payload = output.ToArray();
        if (_json)
        {
            // A second complete parse catches invalid token replacements and duplicate names.
            using var validated = JsonDocument.Parse(payload.AsMemory(), JsonOptions);
        }
        var body = _encoding.Equals(Utf8) ? payload : _encoding.GetBytes(Utf8.GetString(payload));
        if (body.Length + _preamble.Length > MaxBytes) throw new InvalidDataException("保存后的配置文件太大。");
        return [.. _preamble, .. body];
    }

    private sealed class InsertObject
    {
        private readonly Dictionary<string, InsertObject> _children = new(StringComparer.Ordinal);
        private string? _token;

        internal void Add(ReadOnlySpan<string> path, string token)
        {
            if (path.IsEmpty)
            {
                if (_children.Count != 0 || _token is not null && _token != token)
                    throw new InvalidDataException("多个新设置的存储位置冲突。");
                _token = token;
                return;
            }
            if (_token is not null) throw new InvalidDataException("无法安全合并新增的设置项。");
            if (!_children.TryGetValue(path[0], out var child)) _children.Add(path[0], child = new());
            child.Add(path[1..], token);
        }

        internal string Content() => string.Join(",", _children.Select(c =>
            JsonSerializer.Serialize(c.Key, TextOptions) + ":" + (c.Value._token ?? "{" + c.Value.Content() + "}")));
    }

    private static string Encode(ScriptSettingField field, string value)
    {
        if (field.Kind == ScriptSettingKind.MultiChoice)
        {
            try
            {
                if (value.Length <= MaxTextLength && JsonSerializer.Deserialize<string[]>(value) is { } selected
                    && field.Choices is { } options && selected.Distinct(StringComparer.Ordinal).Count() == selected.Length
                    && selected.All(s => options.Any(c => c.Value == s)) && field.Verify?.Invoke(value) != false)
                    return JsonSerializer.Serialize(options.Where(c => selected.Contains(c.Value, StringComparer.Ordinal))
                        .Select(c => c.Value), TextOptions);
            }
            catch (JsonException)
            {
                FailureLog.Write("script-settings.multi-choice-invalid", level: FailureLog.Level.Warning);
            }
            throw new InvalidDataException($"「{field.Label}」的多选值不符合要求。");
        }
        if (value.Length > MaxTextLength || value.Any(char.IsControl) || (field.Choices is { } choices
            && !choices.Any(c => c.Value == value)) || field.Verify?.Invoke(value) == false)
            throw new InvalidDataException($"「{field.Label}」的值不符合该配置的要求。");

        if (field.Kind == ScriptSettingKind.Boolean)
        {
            if (value is not ("true" or "false")) throw new InvalidDataException("开关值无效。");
            return value;
        }
        if (field.Kind is ScriptSettingKind.Integer or ScriptSettingKind.Number)
        {
            if (value.Trim() != value || !TryJsonNumber(value) ||
                (field.Kind == ScriptSettingKind.Integer && (value.Contains('.') || value.Contains('e', StringComparison.OrdinalIgnoreCase))))
                throw new InvalidDataException($"「{field.Label}」须填写有效的{(field.Kind == ScriptSettingKind.Integer ? "整数" : "数字")}。");
            return value;
        }
        if (field.Storage == ScriptSettingStorage.Json) return JsonSerializer.Serialize(value, TextOptions);
        if (field.Storage == ScriptSettingStorage.Quoted)
            return "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
        if (value.Trim() != value || value.Contains('#') || value.Contains(';') || value.Contains('"') || value.Contains('\''))
            throw new InvalidDataException($"「{field.Label}」不能包含引号、注释标记或首尾空格。");
        return value;
    }

    internal static bool TryJsonNumber(string raw)
    {
        if (raw.Length is 0 or > 128 || !double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            || !double.IsFinite(number)) return false;
        // JSON has stricter syntax than the floating-point parser (no +, no leading zero).
        return JsonNumber.IsMatch(raw);
    }

    private List<ScriptSettingField> ReadJsonFields(byte[] utf8)
    {
        var buffer = new List<ScriptSettingField>();
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions
        {
            AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = JsonOptions.MaxDepth,
        });
        if (!reader.Read() || reader.TokenType is not (JsonTokenType.StartObject or JsonTokenType.StartArray))
            throw new InvalidDataException("配置应是 JSON 对象或列表。");
        ReadValue(ref reader, [], false);
        if (reader.Read()) throw new InvalidDataException("JSON 文件包含额外内容。");
        return buffer;

        void ReadValue(ref Utf8JsonReader token, List<string> path, bool isProtected)
        {
            var start = checked((int)token.TokenStartIndex);
            switch (token.TokenType)
            {
                case JsonTokenType.StartObject:
                    var startObject = checked((int)token.BytesConsumed);
                    var names = new HashSet<string>(StringComparer.Ordinal);
                    while (token.Read() && token.TokenType != JsonTokenType.EndObject)
                    {
                        var name = token.GetString()!;
                        if (!names.Add(name)) throw new InvalidDataException("配置有重复字段，无法确定脚本实际使用的值。");
                        path.Add(name);
                        if (!token.Read()) throw new InvalidDataException("配置文件尚未写完。");
                        ReadValue(ref token, path, isProtected || Protected(name) || name.Any(char.IsControl));
                        path.RemoveAt(path.Count - 1);
                    }
                    if (!isProtected && JsonObjects.Count < MaxFields)
                        JsonObjects[Pointer(path)] = new(startObject, names.Count > 0);
                    break;
                case JsonTokenType.StartArray:
                    var startArray = checked((int)token.TokenStartIndex);
                    var index = 0;
                    var collectCases = !isProtected && path.Count > 0 && path[^1] is ("selected_cases" or "caseNames" or "value");
                    List<string>? cases = collectCases ? [] : null;
                    while (token.Read() && token.TokenType != JsonTokenType.EndArray)
                    {
                        if (cases is not null)
                        {
                            if (cases.Count < 180 && token.TokenType == JsonTokenType.String && token.GetString() is { } item)
                                cases.Add(item);
                            else cases = null;
                        }
                        path.Add(index.ToString(CultureInfo.InvariantCulture));
                        ReadValue(ref token, path, isProtected);
                        path.RemoveAt(path.Count - 1);
                        index++;
                    }
                    if (cases is not null && buffer.Count <= MaxFields)
                        buffer.Add(Field(path.ToArray(), ScriptSettingKind.MultiChoice, ScriptSettingStorage.Json,
                            JsonSerializer.Serialize(cases, TextOptions), startArray, checked((int)token.BytesConsumed - startArray)));
                    break;
                case JsonTokenType.String:
                case JsonTokenType.Number:
                case JsonTokenType.True:
                case JsonTokenType.False:
                    if (isProtected || path.Count == 0 || buffer.Count > MaxFields) break;
                    var value = token.TokenType == JsonTokenType.String ? token.GetString()! : Utf8.GetString(token.ValueSpan);
                    if (!Displayable(value)) break;
                    var kind = token.TokenType switch
                    {
                        JsonTokenType.String => ScriptSettingKind.Text,
                        JsonTokenType.Number when value.Contains('.') || value.Contains('e', StringComparison.OrdinalIgnoreCase) => ScriptSettingKind.Number,
                        JsonTokenType.Number => ScriptSettingKind.Integer,
                        _ => ScriptSettingKind.Boolean,
                    };
                    buffer.Add(Field(path.ToArray(), kind, ScriptSettingStorage.Json, value, start,
                        checked((int)token.BytesConsumed) - start));
                    break;
            }
            if (_captureTokenSpans && !isProtected && JsonSpans.Count < MaxFields * 2)
                JsonSpans[Pointer(path)] = new(start, checked((int)token.BytesConsumed) - start);
        }
    }
}
