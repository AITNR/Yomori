using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;
using Yomori.Models;

namespace Yomori.Services;

public sealed record ManagedScriptProfile(
    [property: JsonPropertyName("channel_id")] string ChannelId,
    [property: JsonPropertyName("task_id")] string TaskId,
    [property: JsonPropertyName("script_id")] string ScriptId,
    [property: JsonPropertyName("preset_id")] string PresetId,
    [property: JsonPropertyName("package_version")] string PackageVersion,
    [property: JsonPropertyName("entry_sha256")] string EntrySha256,
    [property: JsonPropertyName("domain")] string Domain,
    [property: JsonPropertyName("previous_domain")] string? PreviousDomain)
{
    [JsonPropertyName("revision_sequence")]
    public long RevisionSequence { get; init; }
}

// One enumerated setting per v1 wrapper. Domain/PreviousDomain are the legacy storage names.
internal sealed record ScriptSettingsAdapter(string Script, string Version, string[] Presets,
    string Field, string[] Values, Func<string, string, string> FormatArguments)
{
    internal bool Supports(string script, string preset, string version) =>
        Script == script && Presets.Contains(preset) && Version == version;

    internal bool TryRead(JsonElement patch, out string? value)
    {
        value = null;
        if (patch.ValueKind != JsonValueKind.Object || patch.EnumerateObject().Count() != 1
            || !patch.TryGetProperty(Field, out var field) || field.ValueKind != JsonValueKind.String) return false;
        value = field.GetString();
        return Values.Contains(value);
    }
}

internal static class ManagedScriptSettings
{
    internal static readonly ScriptSettingsAdapter[] Adapters =
    [
        new("okww-dualpc", "1.0.0", ["remaining-natural-sixty", "daily-activity-v1"],
            "tacet_domain", ["chenxin", "fangqing-xifeng"],
            (value, revision) => $"--yomori-managed-settings-v1 {value} {revision}"),
    ];

    internal static ScriptSettingsAdapter? Adapter(ManagedScriptProfile p) =>
        Adapters.SingleOrDefault(a => a.Supports(p.ScriptId, p.PresetId, p.PackageVersion));

    internal static string PatchSchema => string.Join(",", Adapters.GroupBy(a => a.Field).Select(g =>
        JsonSerializer.Serialize(g.Key) + ":" + JsonSerializer.Serialize(new { @enum = g.SelectMany(a => a.Values).Distinct() })));

    internal static int Revoke(List<ManagedScriptProfile> profiles, string id) =>
        profiles.RemoveAll(p => string.Equals(p?.TaskId, id, StringComparison.OrdinalIgnoreCase));

    internal static ManagedScriptProfile Reauthorize(ManagedScriptProfile candidate, ManagedScriptProfile? old)
    {
        if (old == null || old.ScriptId != candidate.ScriptId || old.PresetId != candidate.PresetId
            || Adapter(candidate) is not { } adapter || !adapter.Values.Contains(old.Domain)) return candidate;
        return candidate with
        {
            Domain = old.Domain,
            PreviousDomain = adapter.Values.Contains(old.PreviousDomain) && old.PreviousDomain != old.Domain ? old.PreviousDomain : null,
            RevisionSequence = checked(old.RevisionSequence + 1),
        };
    }

    internal static string? Conflict(TaskConfig task, ManagedScriptProfile p)
    {
        if (!Valid(p) || task.ChannelId != p.ChannelId || task.McpTaskId != p.TaskId || !task.IsScriptTask
            || (!string.IsNullOrEmpty(task.ScriptProjectId) && task.ScriptProjectId != p.ScriptId)
            || (!string.IsNullOrEmpty(task.LaunchPresetId) && task.LaunchPresetId != p.PresetId)) return "BINDING";
        if (task.UseArgs || !string.IsNullOrEmpty(task.Args)) return "ARGUMENTS";
        if (task.WaitMode != WaitModes.DirectProcess || task.TimeoutAction != TimeoutActions.KillAndContinue) return "WAIT_MODE";
        if (task.CloseGameOnScriptExit) return "CLEANUP";
        if (task.ExternalLogActive) return "EXTERNAL_LOG";
        if (task.HasSubtasks) return "SUBTASKS";
        if (task.StartupClick?.Enabled == true || task.KeywordFallbackEnabled) return "STARTUP_INPUT";
        return null;
    }

    private static bool Id(string? value) => value is { Length: > 0 and <= 128 }
        && value.All(c => c is (>= '0' and <= '9') or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '-' or '_');

    private static bool Sha(string? value) => value is { Length: 64 }
        && value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    internal static bool Valid(ManagedScriptProfile? profile) => profile is not null
        && Id(profile.ChannelId) && Id(profile.TaskId) && Sha(profile.EntrySha256)
        && Adapter(profile) is { } adapter && adapter.Values.Contains(profile.Domain)
        && (profile.PreviousDomain is null || (adapter.Values.Contains(profile.PreviousDomain) && profile.PreviousDomain != profile.Domain))
        && profile.RevisionSequence >= 0;

    internal static string Revision(ManagedScriptProfile profile) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(profile))).ToLowerInvariant();

    internal static string Arguments(ManagedScriptProfile profile)
    {
        if (!Valid(profile)) throw new ArgumentException("Managed script profile is not admissible.", nameof(profile));
        return Adapter(profile)!.FormatArguments(profile.Domain, Revision(profile));
    }

    internal static bool CheckEntry(ManagedScriptProfile profile, string? entry) =>
        Valid(profile) && EntryDigest(entry) == profile.EntrySha256;

    internal static string? EntryDigest(string? entry, CancellationToken cancellation = default)
    {
        if (!OperatingSystem.IsWindows() || entry is not { Length: >= 8 and <= 1024 }
            || !char.IsAsciiLetter(entry[0]) || entry[1] != ':' || entry[2] != Path.DirectorySeparatorChar
            || entry.AsSpan(2).IndexOfAny(':', '%', '/') >= 0 || entry.Any(char.IsControl)
            || !string.Equals(Path.GetExtension(entry), ".exe", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var full = Path.GetFullPath(entry);
            if (!string.Equals(full, entry, StringComparison.OrdinalIgnoreCase) || new DriveInfo(full[..3]).DriveType != DriveType.Fixed) return null;
            // Inspect path components from the drive downward, never traversing a reparse point.
            var part = full[..3];
            foreach (var name in full[3..].Split(Path.DirectorySeparatorChar))
            {
                if (name.Length == 0 || name is "." or ".." || name.EndsWith('.') || name.EndsWith(' ')) return null;
                part = Path.Combine(part, name);
                if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0) return null;
            }
            using var file = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length < 2
                || !GetFileInformationByHandle(file.SafeFileHandle, out var info)
                || info.NumberOfLinks != 1 || (info.Attributes & (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0
                || file.ReadByte() != 'M' || file.ReadByte() != 'Z') return null;
            file.Position = 0;
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[65536];
            int count;
            while ((count = file.Read(buffer)) != 0)
            {
                cancellation.ThrowIfCancellationRequested();
                digest.AppendData(buffer, 0, count);
            }
            return Convert.ToHexString(digest.GetHashAndReset()).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            FailureLog.Write("mcp.managed-settings.entry-rejected", code: ex.HResult,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoByHandle
    {
        public uint Attributes;
        public uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint VolumeSerial, SizeHigh, SizeLow, NumberOfLinks, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfoByHandle info);
}
