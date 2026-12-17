using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

internal sealed record ScriptSettingsInstallation(string Entry, string Root, string Origin)
{
    public string Label => $"{Origin} · {Path.GetFileName(Root)} · {Path.GetFileName(Entry)}";
}

internal sealed record ScriptSettingsCandidate(string Root, string RelativePath, string Method, string? Instance = null, bool Preferred = false)
{
    public string Label => (Preferred ? "当前文件 · " : "") + (string.IsNullOrEmpty(Instance) ? $"{RelativePath}  ·  {Method}" : $"{Instance}  ·  {RelativePath}");
}

internal static class ScriptSettingsCatalog
{
    private const string Prefix = "Yomori.ScriptSettings.Projects.";
    private const int MaxCandidates = 160;
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private static readonly Lazy<LaunchProject[]> Offline = new(ReadOffline);
    internal static readonly string ManagedRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Yomori", "ScriptPackages");
    internal static readonly (string Label, string Pattern)[] ConfigFilters =
    [
        ("JSON", ".json"), ("JSONC", ".jsonc"), ("YAML", ".yaml"), ("YML", ".yml"), ("INI", ".ini"),
        ("TOML", ".toml"), ("配置", ".cfg"), ("Properties", ".properties"),
    ];

    internal static IReadOnlyList<LaunchProject> Projects(LaunchPresetLibrary library) =>
        ReferenceEquals(library, LaunchPresetStore.Baseline) ? Offline.Value : library.Projects;

    private static LaunchProject[] ReadOffline()
    {
        var assembly = typeof(ScriptSettingsCatalog).Assembly;
        return assembly.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal))
            .Select(n =>
            {
                using var stream = assembly.GetManifestResourceStream(n)!;
                var project = JsonSerializer.Deserialize<LaunchProject>(stream) ?? throw new InvalidDataException();
                project.Id = n[Prefix.Length..^5];
                return project;
            }).ToArray();
    }

    internal static bool MatchesEntry(LaunchPresetLibrary library, LaunchProject project, string path)
    {
        var frontend = LaunchPresetResolver.FindFrontend(library, project.Frontend);
        return project.Entries.Concat(frontend?.Entries ?? []).Any(n => Paths.Equals(n, Path.GetFileName(path)));
    }

    internal static ScriptSettingsInstallation? FromEntry(string? path, string origin)
    {
        var clean = path?.Trim().Trim('"');
        if (ScriptSettingFiles.LocalPath(clean, false) is not { } entry ||
            Path.GetExtension(entry).ToLowerInvariant() is not (".exe" or ".py" or ".cmd" or ".bat") ||
            Path.GetDirectoryName(entry) is not { } root) return null;
        return new(entry, root, origin);
    }

    internal static IReadOnlyList<ScriptSettingsInstallation> Installations(LaunchPresetLibrary library, LaunchProject project,
        IReadOnlyList<string> tasks, CancellationToken cancellation)
    {
        var targets = new Dictionary<string, ScriptSettingsInstallation>(Paths);
        foreach (var task in tasks.Take(256))
        {
            cancellation.ThrowIfCancellationRequested();
            if (FromEntry(task, "任务使用") is { } target) targets.TryAdd(target.Root, target);
        }
        var folder = ScriptSetup.Folder(ManagedRoot, project);
        if (ScriptSettingFiles.LocalPath(folder, directory: true) is not { } managed) return targets.Values.ToArray();
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true, RecurseSubdirectories = true, MaxRecursionDepth = 3,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        foreach (var path in Directory.EnumerateFiles(managed, "*", options).Take(16000))
        {
            cancellation.ThrowIfCancellationRequested();
            if (MatchesEntry(library, project, path) && FromEntry(path, "已下载") is { } target)
                targets.TryAdd(target.Root, target);
            if (targets.Count >= 48) break;
        }
        return targets.Values.ToArray();
    }

    internal static string Frontend(LaunchProject project) => project.Id switch
    {
        "maa-punish" => "mfw", "maaend" => "mxu", "man" => "picli", _ => project.Frontend,
    };

    internal static IReadOnlyList<ScriptSettingsCandidate> Discover(LaunchProject project, ScriptSettingsInstallation install,
        CancellationToken cancellation)
    {
        var root = install.Root;
        var candidates = new Dictionary<string, ScriptSettingsCandidate>(Paths);
        var roots = new List<string> { root };
        var labelIssueReported = false;
        if (Path.GetFileName(root).ToLowerInvariant() is "bin" or "app" or "win-x64" or "runtime" &&
            Path.GetDirectoryName(root) is { } parent && ScriptSettingFiles.LocalPath(parent, true) is { } validated)
            roots.Add(validated);

        if (project.Id == "sra")
        {
            var roaming = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SRA");
            if (ScriptSettingFiles.LocalPath(roaming, true) is { } profiles)
            {
                Add(profiles, "settings.json", "SRA 当前用户设置");
                Glob(profiles, "configs", "*.json", "SRA 当前用户任务", false);
            }
        }

        foreach (var folder in roots)
        {
            if (ScriptRepresentativeLocations.Supports(project.Id))
            {
                foreach (var item in ScriptRepresentativeLocations.Discover(project.Id, folder, cancellation))
                    Add(folder, item.RelativePath, item.Method, item.Caption, item.Preferred);
                if (candidates.Count > 0) break;
                continue;
            }
            var frontend = Frontend(project);
            if (frontend is "mfaa" or "mxu" or "mfw" or "picli" || HasInterface(folder))
            {
                Glob(folder, "config/instances", "*.json", "MFAAvalonia 实例", false);
                Glob(folder, "config", "mxu-*.json", "MXU 实例", false);
                Glob(folder, "config/configs", "*.json", "MFW-PyQt6 实例", false);
                Add(folder, "config/maa_pi_config.json", "MaaPiCli 配置");
                Add(folder, "config/maa_pi_config.jsonc", "MaaPiCli 配置");
            }
            if (frontend == "oks")
            {
                Glob(folder, "configs", "*.json", "ok-script 配置", true);
                Glob(folder, "config", "*.json", "ok-script 配置", false);
                foreach (var app in project.Entries.Select(Path.GetFileNameWithoutExtension).Distinct(Paths))
                    if (!string.IsNullOrEmpty(app) && app.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                        Glob(folder, $"data/apps/{app}/working/configs", "*.json", "ok-script 配置", true);
            }

            string[] direct = project.Id switch
            {
                "aalc" => new[] { "config.yaml", "config/config.yaml" },
                "asu" => ["info.yml", "info_old.yml"],
                "azurassistant" => ["settings.json"],
                "better-hsr-currency-wars" => ["config.clean.json"],
                "bgi" => ["User/config.json"],
                "lalc" => ["application-settings.json", "data/application-settings.json"],
                "m7a" => ["userdata/config.yaml", "config.yaml"],
                "maa" => ["config/gui.json", "config/gui.new.json"],
                "maa-prts" => ["config/settings.json"],
                "nikkeautoscript" => ["config/nkas.json"],
                "onmyoji-desktop-assistant" => ["data/config.yaml"],
                _ => Array.Empty<string>(),
            };
            foreach (var relative in direct) Add(folder, relative, "已知配置位置");

            if (project.Id is "azurpilot" or "nikkeautoscript" or "maa-verge")
                Glob(folder, "config", "*.json", "项目配置目录", false);
            if (project.Id == "azurpilot")
                Add(folder, "config/userconfig.toml", "AzurPilot 自定义参数");
            if (project.Id == "baas")
                Glob(folder, "config", "config.json", "BAAS 实例", true);
            if (project.Id == "zzz")
            {
                Glob(folder, "config", "*.yml", "一条龙配置", true);
                Glob(folder, "config", "*.yaml", "一条龙配置", true);
            }
            // Only conventional user-configuration names, never recursively scan an arbitrary installation.
            foreach (var name in new[] { "config", "settings", "user_config", "appsettings" })
                foreach (var extension in ConfigFilters.Select(f => f.Pattern))
                    foreach (var dir in new[] { "", "config/", "configs/", "userdata/", "data/", "User/" })
                        Add(folder, dir + name + extension, "待核对的配置文件");
        }
        return candidates.Values.OrderByDescending(x => x.Preferred).ThenBy(x => x.Method == "待核对的配置文件").ThenBy(x => x.RelativePath, Paths).ToArray();

        void Add(string folder, string relative, string label, string? caption = null, bool preferred = false)
        {
            cancellation.ThrowIfCancellationRequested();
            if (candidates.Count >= MaxCandidates || !ScriptSettingFiles.EditablePath(relative) ||
                Path.GetFileNameWithoutExtension(relative).ToLowerInvariant() is "template" or "notices" or "warehouse_items" or
                    "config-location" or "update-state" or "gamedata" or "subprof_cache" or "template_fpy" or "static" or "cache" ||
                ScriptSettingFiles.Existing(folder, relative) is not { } full || candidates.ContainsKey(full)) return;
            string? instance = caption;
            if (label is "MFAAvalonia 实例" or "MFW-PyQt6 实例" or "Maa_bbb · MFW-PyQt6 实例")
            {
                try
                {
                    var field = label == "MFAAvalonia 实例" ? "InstanceName" : "name";
                    instance = PeekInstanceName(full, field);
                    if (string.IsNullOrWhiteSpace(instance) || !ScriptSettingDocument.Displayable(instance)) instance = null;
                    else if (instance.Length > 100) instance = instance[..100];
                }
                catch (Exception e) when (ScriptSettingFiles.IsFileError(e) || e is JsonException)
                {
                    if (!labelIssueReported) FailureLog.Write("script-settings.instance-label-unavailable", level: FailureLog.Level.Warning);
                    labelIssueReported = true;
                }
            }
            candidates.Add(full, new(folder, relative, label, instance, preferred));
        }

        void Glob(string folder, string relativeDirectory, string pattern, string label, bool allowOneSubdir)
        {
            if (ScriptSettingFiles.Existing(folder, relativeDirectory, true) is not { } configDir) return;
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true, RecurseSubdirectories = allowOneSubdir, MaxRecursionDepth = 1,
                AttributesToSkip = FileAttributes.ReparsePoint,
            };
            foreach (var full in Directory.EnumerateFiles(configDir, pattern, options).Take(MaxCandidates))
            {
                Add(folder, Path.GetRelativePath(folder, full), label);
                if (candidates.Count >= MaxCandidates) break;
            }
        }
    }

    private static string? PeekInstanceName(string path, string field)
    {
        // The dropdown needs a label, not the contents of every instance in the installation.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> data = stackalloc byte[4096];
        var total = stream.ReadAtLeast(data, Math.Min(data.Length, (int)Math.Min(stream.Length, data.Length)), throwIfEndOfStream: false);
        var bytes = data[..total];
        if (bytes.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) bytes = bytes[3..];
        var reader = new Utf8JsonReader(bytes, isFinalBlock: total < data.Length, new JsonReaderState(new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, MaxDepth = 48,
        }));
        while (reader.Read())
            if (reader.CurrentDepth == 1 && reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals(field))
                return reader.Read() && reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
        return null;
    }

    private static bool HasInterface(string folder) => new[]
    {
        "interface.json", "interface.jsonc", "assets/interface.json", "assets/interface.jsonc", "resource/interface.json",
        "resources/interface.json", "maafw/interface.json",
    }.Any(p => ScriptSettingFiles.Existing(folder, p) is not null);

    internal static ScriptSettingSnapshot Open(LaunchProject project, ScriptSettingsInstallation? installation, ScriptSettingsCandidate file)
    {
        if (!ScriptSettingFiles.EditablePath(file.RelativePath)) throw new InvalidDataException("此文件不是受支持的用户配置。");
        var document = ScriptSettingDocument.Parse(ScriptSettingFiles.Read(file.Root, file.RelativePath), Path.GetExtension(file.RelativePath),
            captureTokenSpans: project.Id == ScriptRepresentativeLocations.MaaBbb);
        IReadOnlyList<ScriptSettingField> fields = document.Fields.Where(f =>
            f.Kind != ScriptSettingKind.MultiChoice && f.Path[^1].Length <= 160).ToArray();
        var description = file.Method == "ok-script 配置" ? "ok-script · 配置参数" : "本地配置参数";
        ScriptProjectInterface? instructions = null;
        var recognizedMaaShell = false;
        var definitionRoot = installation?.Root ?? file.Root;
        if (document.IsJson)
        {
            using var json = JsonDocument.Parse(document.Text, ScriptSettingDocument.JsonOptions);
            var content = json.RootElement;
            var frontend = Frontend(project);
            if (ScriptProjectInterface.Pick(content, "TaskItems").ValueKind == JsonValueKind.Array ||
                ScriptProjectInterface.Pick(content, "instances").ValueKind == JsonValueKind.Array || frontend == "mfw")
            {
                instructions = ScriptProjectInterface.Load(definitionRoot, project.Id == ScriptRepresentativeLocations.MaaEnd);
                if (instructions is null && !Paths.Equals(definitionRoot, file.Root))
                {
                    instructions = ScriptProjectInterface.Load(file.Root, project.Id == ScriptRepresentativeLocations.MaaEnd);
                    if (instructions is not null) definitionRoot = file.Root;
                }
                var adapter = new ScriptMaaSettings(document, instructions, maaEnd: project.Id == ScriptRepresentativeLocations.MaaEnd,
                    maaBbb: project.Id == ScriptRepresentativeLocations.MaaBbb).Project(content, frontend);
                if (adapter is { } typed)
                {
                    recognizedMaaShell = true;
                    fields = typed.Fields;
                    description = instructions is null ? $"{typed.Adapter} · 未找到选项定义，部分设置不可用"
                        : $"{typed.Adapter} · 脚本选项" + (instructions.Version is { Length: > 0 } version ? $" {version}" : "");
                }
            }
        }
        if (!recognizedMaaShell && project.Id is (ScriptRepresentativeLocations.MaaEnd or ScriptRepresentativeLocations.MaaBbb))
        {
            fields = [];
            description = "不是受支持的脚本实例配置";
        }
        fields = ScriptStandaloneSettings.Project(project.Id, file.RelativePath, fields);
        fields = ScriptRepresentativeFields.Project(project.Id, file.RelativePath, fields);
        return new(file.Root, file.RelativePath, document, fields, description, instructions?.Definitions, definitionRoot,
            ScriptSettingFiles.HasBackup(file.Root, file.RelativePath));
    }

    internal static bool IsRunning(ScriptSettingsInstallation? installation, string projectId)
    {
        if (installation is null) return false;
        var exactName = Path.GetFileNameWithoutExtension(installation.Entry);
        string[] auxiliary = projectId switch
        {
            ScriptRepresentativeLocations.March7 => ["March7th Launcher", "March7th Assistant"],
            ScriptRepresentativeLocations.OkAp => ["ok-ap", "python", "pythonw"],
            _ => [],
        };
        var names = (Path.GetExtension(installation.Entry).Equals(".exe", StringComparison.OrdinalIgnoreCase)
            ? auxiliary.Append(exactName) : auxiliary).Distinct(Paths);
        var root = Path.TrimEndingDirectorySeparator(installation.Root) + Path.DirectorySeparatorChar;
        foreach (var name in names)
        {
            var strict = Paths.Equals(name, exactName);
            var running = Process.GetProcessesByName(name);
            try
            {
                foreach (var process in running)
                {
                    try
                    {
                        if (process.HasExited) continue;
                        var exe = process.MainModule?.FileName;
                        if (exe is null ? strict : Paths.Equals(exe, installation.Entry) ||
                            exe.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return true;
                    }
                    catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                    {
                        if (e is not InvalidOperationException && strict)
                        {
                            FailureLog.Write("script-settings.running-process-unverified", level: FailureLog.Level.Warning);
                            return true;
                        }
                    }
                }
            }
            finally { foreach (var process in running) process.Dispose(); }
        }
        return false;
    }
}
