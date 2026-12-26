using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;

namespace Yomori.Models;

// Preferences only. No account, live window, frame, conversation or consent can be restored from JSON.
public sealed class SkydiveConfig
{
    public const string Subscription = "subscription";
    public const string Native = "native";
    // Absence is a legacy default; an unknown explicit choice must be reselected.
    [JsonPropertyName("preferred_mode")] public string PreferredMode { get; set; } = Subscription;
    [JsonPropertyName("default_model")] public string DefaultModel { get; set; } = "";
    [JsonPropertyName("default_engine")] public string DefaultEngine { get; set; } = "";
    [JsonPropertyName("profiles")] public List<SkydiveProfile> Profiles { get; set; } = new();

    public SkydiveConfig Copy() => new()
    {
        PreferredMode = PreferredMode,
        DefaultModel = DefaultModel,
        DefaultEngine = DefaultEngine,
        Profiles = Profiles.Select(p => p with { }).ToList()
    };

    public void Sanitize()
    {
        if (PreferredMode is not (Subscription or Native)) PreferredMode = "";
        DefaultModel = Model(DefaultModel);
        DefaultEngine = Model(DefaultEngine);
        Profiles ??= new();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Profiles.RemoveAll(p => p == null);
        for (int i = 0; i < Profiles.Count; i++)
        {
            var p = Profiles[i];
            var id = p.Id;
            if (!Guid.TryParseExact(id, "N", out _) || !ids.Add(id))
            {
                do { id = Guid.NewGuid().ToString("N"); } while (!ids.Add(id));
            }
            var name = p.Name?.Trim();
            Profiles[i] = p with
            {
                Id = id,
                Name = name is { Length: > 0 and <= 64 } ? name : $"窗口 {i + 1}",
                ChannelId = p.ChannelId ?? "",
                ProcessExe = ValidExe(p.ProcessExe) ? p.ProcessExe : "",
                ModelOverride = Model(p.ModelOverride),
                EngineOverride = Model(p.EngineOverride),
                InstructionTemplate = p.InstructionTemplate is { Length: <= 1000 } ? p.InstructionTemplate : ""
            };
        }
    }

    private static string Model(string? value) => value is { Length: > 0 and <= 128 } && !value.Any(char.IsControl) ? value : "";
    public static bool ValidExe(string? value) => value is { Length: >= 5 and <= 255 } &&
        value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        value.IndexOfAny(new[] { '\\', '/', ':' }) < 0;

    public string? ResolveModel(string modelOverride, IReadOnlyList<string> available) => Resolve(modelOverride, DefaultModel, available);
    public string? ResolveEngine(string engineOverride, IReadOnlyList<string> available) => Resolve(engineOverride, DefaultEngine, available);

    private static string? Resolve(string selected, string fallback, IReadOnlyList<string> available)
    {
        string id = selected.Length == 0 ? fallback : selected;
        return id.Length == 0 ? available.FirstOrDefault() : available.Contains(id) ? id : null;
    }
}

public sealed record SkydiveProfile
{
    [JsonPropertyName("id")] public string Id { get; init; } = Guid.NewGuid().ToString("N");
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("channel_id")] public string ChannelId { get; init; } = "";
    [JsonPropertyName("process_exe")] public string ProcessExe { get; init; } = "";
    [JsonPropertyName("model_override")] public string ModelOverride { get; init; } = "";
    [JsonPropertyName("engine_override")] public string EngineOverride { get; init; } = "";
    [JsonPropertyName("instruction_template")] public string InstructionTemplate { get; init; } = "";
    public string TemplateFor(string? channelId) => !string.IsNullOrWhiteSpace(channelId) &&
        string.Equals(ChannelId, channelId, StringComparison.OrdinalIgnoreCase) ? InstructionTemplate : "";
    public override string ToString() => Name;
}
