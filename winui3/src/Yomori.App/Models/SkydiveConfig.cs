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
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("control_enabled")] public bool ControlEnabled { get; set; }
    [JsonPropertyName("external_enabled")] public bool ExternalEnabled { get; set; }
    [JsonPropertyName("voice_enabled")] public bool VoiceEnabled { get; set; }
    [JsonPropertyName("microphone_id")] public string MicrophoneId { get; set; } = "";
    [JsonPropertyName("realtime_model")] public string RealtimeModel { get; set; } = "sd-fast";
    [JsonPropertyName("reasoning_effort")] public string ReasoningEffort { get; set; } = "low";
    [JsonPropertyName("drive_profile_id")] public string DriveProfileId { get; set; } = "";
    [JsonIgnore] public SkydiveProfile? DriveProfile => Profiles.FirstOrDefault(p => p.Id == DriveProfileId && !string.IsNullOrEmpty(DriveProfileId));
    // Kept only for round-trip compatibility with pre-realtime versions. Never used for routing.
    [JsonPropertyName("preferred_mode")] public string PreferredMode { get; set; } = Subscription;
    [JsonPropertyName("default_model")] public string DefaultModel { get; set; } = "";
    [JsonPropertyName("default_engine")] public string DefaultEngine { get; set; } = "";
    [JsonPropertyName("profiles")] public List<SkydiveProfile> Profiles { get; set; } = new();

    public SkydiveConfig Copy() => new()
    {
        Enabled = Enabled, ControlEnabled = ControlEnabled, ExternalEnabled = ExternalEnabled,
        VoiceEnabled = VoiceEnabled, MicrophoneId = MicrophoneId,
        RealtimeModel = RealtimeModel, ReasoningEffort = ReasoningEffort, DriveProfileId = DriveProfileId,
        PreferredMode = PreferredMode,
        DefaultModel = DefaultModel,
        DefaultEngine = DefaultEngine,
        Profiles = Profiles.Select(p => p with { }).ToList()
    };

    public void Sanitize()
    {
        if (PreferredMode is not (Subscription or Native)) PreferredMode = "";
        if (MicrophoneId is not { Length: <= 512 } || MicrophoneId.Any(char.IsControl))
        {
            MicrophoneId = "";
            VoiceEnabled = false;
        }
        RealtimeModel = Model(RealtimeModel);
        if (ReasoningEffort is not ("low" or "medium" or "high")) ReasoningEffort = "";
        Profiles ??= new();
        if (!Guid.TryParseExact(DriveProfileId, "N", out _) || Profiles.Count(p => p != null && p.Id == DriveProfileId) != 1)
            DriveProfileId = "";
        DefaultModel = Model(DefaultModel);
        DefaultEngine = Model(DefaultEngine);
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
                Strategy = p.Strategy is "absolute" or "relative" ? p.Strategy : "auto",
                Horizontal = Math.Clamp(p.Horizontal, 10, 200), Vertical = Math.Clamp(p.Vertical, 10, 200),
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

}

public sealed record SkydiveProfile
{
    [JsonPropertyName("id")] public string Id { get; init; } = Guid.NewGuid().ToString("N");
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("channel_id")] public string ChannelId { get; init; } = "";
    [JsonPropertyName("process_exe")] public string ProcessExe { get; init; } = "";
    [JsonPropertyName("input_strategy")] public string Strategy { get; init; } = "auto";
    [JsonPropertyName("horizontal_percent")] public int Horizontal { get; init; } = 100;
    [JsonPropertyName("vertical_percent")] public int Vertical { get; init; } = 100;
    [JsonPropertyName("invert_vertical")] public bool Invert { get; init; }
    [JsonPropertyName("model_override")] public string ModelOverride { get; init; } = "";
    [JsonPropertyName("engine_override")] public string EngineOverride { get; init; } = "";
    [JsonPropertyName("instruction_template")] public string InstructionTemplate { get; init; } = "";
    public string TemplateFor(string? channelId) => !string.IsNullOrWhiteSpace(channelId) &&
        string.Equals(ChannelId, channelId, StringComparison.OrdinalIgnoreCase) ? InstructionTemplate : "";
    public override string ToString() => Name;
}
