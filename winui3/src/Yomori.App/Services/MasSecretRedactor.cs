using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>
/// Collects credential values from MAS profiles (scripts, multiple accounts and plans) and
/// redacts them from logs, history and notifications. If the safe collection limit is
/// exceeded, every non-empty value is hidden instead of letting an unregistered secret leak.
/// </summary>
internal sealed class MasSecretRedactor
{
    internal const int DefaultMaxSecrets = 1024;
    internal const int DefaultMaxSecretCharacters = 512 * 1024;
    private const int MaxDepth = 64;
    private const string Replacement = "***";

    private readonly string[] _secrets;
    private readonly bool _overflow;
    private readonly int _maxSecretLength;

    private MasSecretRedactor(string[] secrets, bool overflow, int maxSecretLength)
    {
        _secrets = secrets;
        _overflow = overflow;
        _maxSecretLength = maxSecretLength;
    }

    internal bool Overflow => _overflow;
    internal int Count => _secrets.Length;

    internal static MasSecretRedactor Create(
        JsonNode? profile,
        IReadOnlyList<MasConfigField>? fields = null,
        int maxSecrets = DefaultMaxSecrets,
        int maxCharacters = DefaultMaxSecretCharacters)
    {
        var collector = new Collector(
            Math.Max(1, maxSecrets),
            Math.Max(1, maxCharacters),
            fields);
        collector.Collect(profile);
        if (collector.Overflow)
            return new MasSecretRedactor(Array.Empty<string>(), overflow: true, maxSecretLength: 0);

        var ordered = collector.Secrets
            .OrderByDescending(value => value.Length)
            .ThenBy(value => value, StringComparer.Ordinal)
            .ToArray();
        return new MasSecretRedactor(ordered, overflow: false,
            maxSecretLength: ordered.Length == 0 ? 0 : ordered[0].Length);
    }

    internal string Redact(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        if (_overflow) return Replacement;
        foreach (var secret in _secrets)
            value = value.Replace(secret, Replacement, StringComparison.Ordinal);
        return value;
    }

    internal string RedactAndTruncate(string value, int max)
    {
        if (max <= 0) return string.Empty;
        if (string.IsNullOrEmpty(value)) return value;
        if (_overflow) return Replacement;
        var limit = max > int.MaxValue - _maxSecretLength ? int.MaxValue : max + _maxSecretLength;
        var scanLength = Math.Min(value.Length, limit);
        var prefix = scanLength == value.Length ? value : value[..scanLength];
        var safe = Redact(prefix);
        return safe.Length <= max ? safe : safe[..max];
    }

    internal string RedactTail(string value, int max)
    {
        if (max <= 0) return string.Empty;
        if (string.IsNullOrEmpty(value)) return value;
        if (_overflow) return Replacement;
        var limit = max > int.MaxValue - _maxSecretLength ? int.MaxValue : max + _maxSecretLength;
        var start = value.Length > limit ? value.Length - limit : 0;
        var suffix = start == 0 ? value : value[start..];
        var safe = Redact(suffix);
        return safe.Length <= max ? safe : safe[^max..];
    }

    internal JsonNode? RedactNode(JsonNode? node)
    {
        if (node is null) return null;
        if (_overflow)
        {
            if (node is JsonArray)
            {
                var hiddenArray = new JsonArray();
                hiddenArray.Add(JsonValue.Create(Replacement));
                return hiddenArray;
            }
            if (node is JsonObject)
            {
                var hiddenObject = new JsonObject();
                hiddenObject[Replacement] = JsonValue.Create(Replacement);
                return hiddenObject;
            }
            return JsonValue.Create(Replacement);
        }
        if (node is JsonObject obj)
        {
            var copy = new JsonObject();
            foreach (var (name, entryValue) in obj)
                copy[name] = RedactNode(entryValue);
            return copy;
        }
        if (node is JsonArray array)
        {
            var copy = new JsonArray();
            foreach (var item in array)
                copy.Add(RedactNode(item));
            return copy;
        }
        if (node is JsonValue value && value.TryGetValue<string>(out var text) && text is not null)
            return JsonValue.Create(Redact(text));
        return node.DeepClone();
    }

    internal static bool IsSensitiveKey(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (MasEditorSchema.IsSensitiveFieldName(name)) return true;
        var lower = name.Trim().ToLowerInvariant();
        if (lower is "id" or "uid" or "user_id" or "account_id" or "accountid" or "key")
            return true;
        if (lower.Contains("pwd", StringComparison.Ordinal) ||
            lower.Contains("cdk", StringComparison.Ordinal) ||
            lower.Contains("webhook", StringComparison.Ordinal) ||
            lower.Contains("api_key", StringComparison.Ordinal) ||
            lower.Contains("api-key", StringComparison.Ordinal) ||
            lower.Contains("apikey", StringComparison.Ordinal) ||
            lower.Contains("access_key", StringComparison.Ordinal) ||
            lower.Contains("access-key", StringComparison.Ordinal) ||
            lower.Contains("accesskey", StringComparison.Ordinal) ||
            lower.Contains("private_key", StringComparison.Ordinal) ||
            lower.Contains("private-key", StringComparison.Ordinal) ||
            lower.Contains("privatekey", StringComparison.Ordinal) ||
            lower.EndsWith("key", StringComparison.Ordinal))
            return true;
        return false;
    }

    internal static string NormalizeSection(string? section)
    {
        var lower = (section ?? string.Empty).Trim().ToLowerInvariant();
        return lower switch
        {
            "users" or "user" or "account" or "accounts" => "account",
            "plans" or "plan" => "plan",
            "script" or "scripts" => "script",
            _ => lower,
        };
    }

    private sealed class Collector
    {
        private readonly int _maxSecrets;
        private readonly long _maxCharacters;
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        private readonly List<string> _secrets = new();
        private readonly Dictionary<string, HashSet<(string Group, string Field)>> _declared =
            new(StringComparer.Ordinal);
        private long _characters;

        internal Collector(int maxSecrets, int maxCharacters, IReadOnlyList<MasConfigField>? fields)
        {
            _maxSecrets = maxSecrets;
            _maxCharacters = maxCharacters;
            if (fields is null) return;
            foreach (var field in fields)
            {
                if (field is null) continue;
                var fieldName = (field.Field ?? string.Empty).Trim();
                if (fieldName.Length == 0) continue;
                var secret = field.Secret ||
                             string.Equals(field.Kind, "secret", StringComparison.OrdinalIgnoreCase) ||
                             IsSensitiveKey(fieldName) ||
                             IsSensitiveKey(field.Kind ?? string.Empty);
                if (!secret) continue;
                var section = NormalizeSection(field.Section);
                var group = (field.Group ?? string.Empty).Trim();
                if (!_declared.TryGetValue(section, out var set))
                    _declared[section] = set = new HashSet<(string Group, string Field)>();
                set.Add((group, fieldName));
            }
        }

        internal bool Overflow { get; private set; }
        internal IReadOnlyList<string> Secrets => _secrets;

        internal void Collect(JsonNode? profile)
        {
            if (profile is JsonObject root)
            {
                CollectDeclared(root["script"], "script");
                CollectDeclared(root["user"], "account");
                if (root["users"] is JsonObject users)
                {
                    foreach (var (_, user) in users)
                        CollectDeclared(user, "account");
                }
                if (root["plans"] is JsonObject plans)
                {
                    foreach (var (_, plan) in plans)
                        CollectDeclared(plan, "plan");
                }
            }
            Walk(profile, 0);
        }

        private void CollectDeclared(JsonNode? node, string section)
        {
            if (Overflow || node is null || !_declared.TryGetValue(section, out var fields)) return;
            if (node is not JsonObject root) return;
            foreach (var (group, field) in fields)
            {
                if (Overflow) return;
                if (group.Length == 0)
                {
                    foreach (var (_, groupNode) in root)
                    {
                        if (groupNode is JsonObject groupObject &&
                            groupObject.TryGetPropertyValue(field, out var value))
                            CollectValue(value, 0);
                    }
                    continue;
                }
                if (root.TryGetPropertyValue(group, out var groupValue) &&
                    groupValue is JsonObject fieldsNode &&
                    fieldsNode.TryGetPropertyValue(field, out var fieldValue))
                    CollectValue(fieldValue, 0);
            }
        }

        private void Walk(JsonNode? node, int depth)
        {
            if (Overflow || node is null) return;
            if (depth > MaxDepth)
            {
                Overflow = true;
                return;
            }
            if (node is JsonObject obj)
            {
                foreach (var (name, value) in obj)
                {
                    if (Overflow) return;
                    if (IsSensitiveKey(name))
                        CollectValue(value, depth + 1);
                    else
                        Walk(value, depth + 1);
                }
            }
            else if (node is JsonArray array)
            {
                foreach (var item in array)
                {
                    if (Overflow) return;
                    Walk(item, depth + 1);
                }
            }
        }

        private void CollectValue(JsonNode? node, int depth)
        {
            if (Overflow || node is null) return;
            if (depth > MaxDepth)
            {
                Overflow = true;
                return;
            }
            switch (node)
            {
                case JsonValue value when value.TryGetValue<string>(out var text):
                    if (text is not null) Add(text);
                    break;
                case JsonObject obj:
                    foreach (var (_, child) in obj)
                    {
                        if (Overflow) return;
                        CollectValue(child, depth + 1);
                    }
                    break;
                case JsonArray array:
                    foreach (var item in array)
                    {
                        if (Overflow) return;
                        CollectValue(item, depth + 1);
                    }
                    break;
            }
        }

        private void Add(string text)
        {
            if (Overflow || string.IsNullOrWhiteSpace(text)) return;
            if (!_seen.Add(text)) return;
            if (_secrets.Count >= _maxSecrets || text.Length > _maxCharacters - _characters)
            {
                Overflow = true;
                _secrets.Clear();
                _seen.Clear();
                _characters = 0;
                return;
            }
            _secrets.Add(text);
            _characters += text.Length;
        }
    }
}
