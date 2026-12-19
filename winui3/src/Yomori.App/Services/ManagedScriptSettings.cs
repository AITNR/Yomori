using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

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

internal static class ManagedScriptSettings
{
    private const int MaxEntryBytes = 32 * 1024 * 1024;

    private static bool Id(string? value) => value is { Length: > 0 and <= 128 }
        && value.All(c => c is (>= '0' and <= '9') or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '-' or '_');

    private static bool Sha(string? value) => value is { Length: 64 }
        && value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private static bool Domain(string? value) => value is "chenxin" or "fangqing-xifeng";
    internal static bool Valid(ManagedScriptProfile? profile) => profile is not null
        && Id(profile.ChannelId) && Id(profile.TaskId)
        && profile.ScriptId == "okww-dualpc" && profile.PresetId is ("remaining-natural-sixty" or "daily-activity-v1")
        && profile.PackageVersion == "1.0.0" && Sha(profile.EntrySha256) && Domain(profile.Domain)
        && (profile.PreviousDomain is null || (Domain(profile.PreviousDomain) && profile.PreviousDomain != profile.Domain))
        && profile.RevisionSequence >= 0;

    internal static string Revision(ManagedScriptProfile profile) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(profile))).ToLowerInvariant();

    internal static string Arguments(ManagedScriptProfile profile)
    {
        if (!Valid(profile)) throw new ArgumentException("Managed script profile is not admissible.", nameof(profile));
        return "--yomori-managed-settings-v1 " + profile.Domain + " " + Revision(profile);
    }

    internal static bool CheckEntry(ManagedScriptProfile profile, string? entry)
    {
        if (!OperatingSystem.IsWindows() || !Valid(profile) || entry is not { Length: >= 8 and <= 1024 }
            || !char.IsAsciiLetter(entry[0]) || entry[1] != ':' || entry[2] != Path.DirectorySeparatorChar
            || entry.AsSpan(2).IndexOfAny(':', '%', '/') >= 0 || entry.Any(char.IsControl)
            || !string.Equals(Path.GetExtension(entry), ".exe", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            var full = Path.GetFullPath(entry);
            if (!string.Equals(full, entry, StringComparison.OrdinalIgnoreCase) || new DriveInfo(full[..3]).DriveType != DriveType.Fixed) return false;
            // Inspect path components from the drive downward, never traversing a reparse point.
            var part = full[..3];
            foreach (var name in full[3..].Split(Path.DirectorySeparatorChar))
            {
                if (name.Length == 0 || name is "." or ".." || name.EndsWith('.') || name.EndsWith(' ')) return false;
                part = Path.Combine(part, name);
                if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0) return false;
            }
            using var file = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length is < 2 or > MaxEntryBytes
                || !GetFileInformationByHandle(file.SafeFileHandle, out var info)
                || info.NumberOfLinks != 1 || (info.Attributes & (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0
                || file.ReadByte() != 'M' || file.ReadByte() != 'Z') return false;
            file.Position = 0;
            return string.Equals(Convert.ToHexString(SHA256.HashData(file)), profile.EntrySha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            FailureLog.Write("mcp.managed-settings.entry-rejected", code: ex.HResult,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return false;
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
