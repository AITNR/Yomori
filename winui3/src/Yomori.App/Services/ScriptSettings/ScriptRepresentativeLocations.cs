using System.Text.Json;

namespace Yomori.Services;

internal sealed record ScriptRepresentativeLocation(string RelativePath, string Method, string? Caption = null, bool Preferred = false);

/// <summary>Verified user data, not launchers, caches, configuration schemas, or arbitrary installations.</summary>
internal static class ScriptRepresentativeLocations
{
    private const int MaxProfiles = 80;
    internal const string MaaEnd = "maaend", March7 = "m7a", MaaBbb = "maabbb", OkAp = "okap";
    internal static bool Supports(string project) => project is MaaEnd or March7 or MaaBbb or OkAp;

    internal static IReadOnlyList<ScriptRepresentativeLocation> Discover(string project, string root, CancellationToken token)
    {
        return project switch
        {
            MaaEnd => FindMaaEnd(root),
            March7 => FindMarch7(root, token),
            MaaBbb => FindMaaBbb(root, token),
            OkAp => FindOkAp(root, token),
            _ => [],
        };
    }

    private static IReadOnlyList<ScriptRepresentativeLocation> FindMaaEnd(string root)
    {
        const string standard = "config/mxu-MaaEnd.json";
        // MXU on Windows uses the executable directory, and the desktop filename for PI name MaaEnd.
        if (ScriptSettingFiles.Existing(root, standard) is not null)
            return [new(standard, "MaaEnd · MXU 当前文件", "MaaEnd 配置和实例", true)];
        foreach (var legacy in new[] { "config/mxu.json", "mxu.json" })
        {
            if (ReadObject(root, legacy, ScriptSettingDocument.MaxBytes) is not { } json ||
                ScriptProjectInterface.Pick(json, "instances").ValueKind != JsonValueKind.Array ||
                ScriptProjectInterface.Pick(json, "settings").ValueKind != JsonValueKind.Object) continue;
            return [new(legacy, "MaaEnd · MXU 旧版候选", "旧版 MXU 配置（核对当前版本）")];
        }
        return [];
    }

    private static IReadOnlyList<ScriptRepresentativeLocation> FindMarch7(string root, CancellationToken token)
    {
        const string modern = "userdata/config.yaml", legacy = "config.yaml";
        var modernPresent = ScriptSettingFiles.Existing(root, modern) is not null;
        var legacyPresent = ScriptSettingFiles.Existing(root, legacy) is not null;
        var migration = ReadObject(root, "userdata/migration.json", 32768);
        var moving = migration is { } move && ScriptProjectInterface.String(ScriptProjectInterface.Pick(move, "phase")) == "moving";
        // Match utils.paths.select: while a migration is moving, the original file is still in use.
        var old = legacyPresent && (!modernPresent || moving);
        var output = new List<ScriptRepresentativeLocation>();
        if (old || modernPresent)
            output.Add(new(old ? legacy : modern, "三月七 · 主配置",
                old ? "共享配置和计划（旧版布局）" : "共享配置和计划", true));
        var accountFolder = old ? "settings/accounts" : "userdata/accounts";
        if (ScriptSettingFiles.Existing(root, accountFolder, true) is not { } accounts) return output;
        var n = 0;
        foreach (var profile in Directory.EnumerateDirectories(accounts, "*", DirectoryOptions()).Take(MaxProfiles * 2)
                     .Order(StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            var uid = Path.GetFileName(profile);
            if (uid.Length is < 1 or > 24 || !uid.All(char.IsAsciiDigit)) continue;
            var path = $"{accountFolder}/{uid}/plan.yaml";
            if (ScriptSettingFiles.Existing(root, path) is null) continue;
            output.Add(new(path, "三月七 · 已有独立计划", $"独立计划 {++n}（仅账号使用独立计划时生效）"));
            if (n >= MaxProfiles) break;
        }
        return output;
    }

    private static IReadOnlyList<ScriptRepresentativeLocation> FindMaaBbb(string root, CancellationToken token)
    {
        const string profilesPath = "config/configs";
        if (ScriptSettingFiles.Existing(root, profilesPath, true) is not { } folder) return [];
        var index = ReadObject(root, "config/multi_config.json", 256 * 1024) ?? default;
        var active = ScriptProjectInterface.String(ScriptProjectInterface.Pick(index, "curr_config_id"));
        var known = ScriptProjectInterface.Strings(ScriptProjectInterface.Pick(index, "config_list")).Take(MaxProfiles).ToArray();
        var chosen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<ScriptRepresentativeLocation>();
        if (!string.IsNullOrEmpty(active)) Add(active);
        foreach (var id in known) Add(id);
        foreach (var file in Directory.EnumerateFiles(folder, "*.json", DirectoryOptions()).Take(MaxProfiles * 2))
            Add(Path.GetFileNameWithoutExtension(file));

        void Add(string id)
        {
            token.ThrowIfCancellationRequested();
            if (entries.Count >= MaxProfiles || id.Length is < 1 or > 96 ||
                id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-')) || !chosen.Add(id)) return;
            var relative = $"{profilesPath}/{id}.json";
            if (ScriptSettingFiles.Existing(root, relative) is not null)
                entries.Add(new(relative, "Maa_bbb · MFW-PyQt6 实例", Preferred: id.Equals(active, StringComparison.OrdinalIgnoreCase)));
        }

        return entries;
    }

    private static IReadOnlyList<ScriptRepresentativeLocation> FindOkAp(string root, CancellationToken token)
    {
        var settingsDirs = new[] { "data/apps/ok-ap/working/configs", "configs" };
        // When two layouts exist, the shipped launcher points at working. Do not pick stale root configs.
        var selected = settingsDirs.FirstOrDefault(path => ScriptSettingFiles.Existing(root, path, true) is not null);
        if (selected is null) return [];
        var configs = new List<ScriptRepresentativeLocation>();
        Read(selected, "本地");
        Read(selected + "/cloud", "单独的云游戏配置");

        void Read(string dir, string mode)
        {
            if (ScriptSettingFiles.Existing(root, dir, true) is not { } path) return;
            foreach (var full in Directory.EnumerateFiles(path, "*.json", DirectoryOptions()).Take(MaxProfiles * 2))
            {
                token.ThrowIfCancellationRequested();
                if (configs.Count >= MaxProfiles) break;
                var relative = Path.GetRelativePath(root, full);
                var nativeName = Path.GetFileNameWithoutExtension(full);
                if (!ScriptRepresentativeFields.TryOkApTitle(nativeName, out var title)) continue;
                configs.Add(new(relative, "ok-ap · 脚本配置", $"{title}（{mode}）"));
            }
        }

        return configs;
    }

    private static EnumerationOptions DirectoryOptions() => new()
    {
        IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint,
    };

    private static JsonElement? ReadObject(string root, string relative, int limit)
    {
        if (ScriptSettingFiles.Existing(root, relative) is null) return null;
        try
        {
            var bytes = ScriptSettingFiles.Read(root, relative, limit);
            var start = bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0;
            using var json = JsonDocument.Parse(bytes.AsMemory(start), ScriptSettingDocument.JsonOptions);
            return json.RootElement.ValueKind == JsonValueKind.Object ? json.RootElement.Clone() : null;
        }
        catch (Exception e) when (ScriptSettingFiles.IsFileError(e) || e is JsonException or InvalidDataException)
        {
            FailureLog.Write("script-settings.representative-layout-unreadable", level: FailureLog.Level.Warning);
            return null;
        }
    }
}
