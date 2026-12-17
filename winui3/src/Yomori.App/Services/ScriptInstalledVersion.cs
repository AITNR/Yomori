using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Yomori.Models;

namespace Yomori.Services;

internal sealed record ScriptInstalledVersion(string Value, string Origin, bool CanCompare = true)
{
    internal const string Marker = ".yomori-script-version";

    private static readonly Regex VersionPattern = new(
        @"\A(?:release[-_/])?v?(?<main>[0-9]+(?:\.[0-9]+){1,3})(?:-(?<pre>[0-9a-z]+(?:[.-][0-9a-z]+)*))?(?:\+[0-9a-z]+(?:[.-][0-9a-z]+)*)?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex PythonVersion = new(
        "^[ \\t]*(?:VERSION|__version__|myversion)[ \\t]*=[ \\t]*[\"']([^\"'\\r\\n]+)[\"']",
        RegexOptions.Multiline | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex FolderVersion = new(
        @"(?<=[\s_-])v?(?<version>[0-9]+(?:\.[0-9]+){1,3}(?:-(?:alpha|beta|rc|nightly|preview)(?:[.-]?[0-9]+)*)?)(?=$|[\s_-])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex FolderPlatform = new(
        @"(?:[-_ ](?:windows|win(?:32|64)?|x86[-_]64|x86|x64|aarch64|amd64|arm64|mffaa|mfaa|mxu|picli))+$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly string[] MaaManifests =
        ["interface.json", "interface.jsonc", "assets/interface.json", "assets/interface.jsonc", "resource/interface.json"];

    private static readonly Dictionary<string, string> OkApplications = new(StringComparer.OrdinalIgnoreCase)
    {
        ["okww"] = "ok-ww", ["okgi"] = "ok-gi", ["okgf2"] = "ok-gf2", ["oknte"] = "ok-nte",
        ["okef"] = "ok-ef", ["okkes"] = "ok-kes", ["okonmyoji"] = "ok-Onmyoji", ["oketheria"] = "ok-er",
    };

    internal static ScriptInstalledVersion? Read(LaunchProject project, string scriptPath)
    {
        var path = Environment.ExpandEnvironmentVariables(scriptPath.Trim().Trim('"'));
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path) || Path.GetDirectoryName(path) is not { } directory)
            return null;

        var oneDragon = project.Id == OneDragonInstallation.ProjectId;
        if (oneDragon && OneDragonInstallation.GetSourceRoot(path) is { } sourceRoot)
            directory = sourceRoot;

        var roots = new List<string> { directory };
        // 移到安装根目录仅用于已知的入口子目录，例如 maafw\MaaPiCli.exe。
        if (IsEntrySubdirectory(Path.GetFileName(directory)) && Path.GetDirectoryName(directory) is { Length: > 0 } parent)
            roots.Add(parent);

        var maaProject = project.Frontend is "mfaa" or "mxu" or "picli" or "mfw" || project.Id is "maaend" or "man";
        var okProject = OkApplications.TryGetValue(project.Id, out var appName);
        foreach (var root in roots)
        {
            var version = project.Id switch
            {
                // 三月七的内置更新器读取这个文件，历史目录名可能仍是首次解压时的版本。
                "m7a" => ReadTextVersion(root, "assets/config/version.txt"),
                OneDragonInstallation.ProjectId => ReadPythonVersion(root, "src/one_dragon/version.py"),
                "sra" => ReadPythonVersion(root, "SRACore/util/const.py"),
                "baah" => ReadPythonVersion(root, "modules/configs/myversion.py"),
                _ when okProject => ReadOkVersion(root, appName!),
                _ when maaProject => ReadMaaVersion(project, root),
                _ => null,
            };
            if (version is not null) return version;
        }

        // 兼容旧下载记录及发布包中最多三层的入口目录。
        for (var level = 0; level < 4 && directory is not null; level++, directory = Path.GetDirectoryName(directory))
        {
            var content = ReadSmallText(Path.Combine(directory, Marker));
            if (content is null) continue;
            var lines = content.Trim().Split('\n', StringSplitOptions.TrimEntries);
            if (lines.Length == 2 && project.Id.Equals(lines[0], StringComparison.OrdinalIgnoreCase)
                && VersionFrom(lines[1], "Yomori 下载记录") is { } receipt)
                return receipt;
        }

        // 项目发布版本和通用前端版本可能不同，程序属性仅用于使用独立主程序的项目。
        // 一条龙分别显示启动器版本与代码版本，EXE 属性不能代替代码版本。
        if (!oneDragon && (!maaProject || project.Id == "baah") && !okProject && ReadExecutable(project, path) is { } executable)
            return executable;

        foreach (var root in roots)
        {
            if (project.Id == "baah" && ReadJsonVersion(root, "DATA/CONFIGS/software_config.json", json =>
                    VersionFrom(StringProperty(json, "NOWVERSION"), "BAAH 配置记录，仅供参考")) is { } cached)
                return cached with { CanCompare = false };
            if (ReadFolderVersion(project, root) is { } folder) return folder;
        }
        return null;
    }

    internal static string? Normalize(string? raw)
    {
        if (raw is null || raw.Length > 120) return null;
        var match = VersionPattern.Match(raw.Trim());
        if (!match.Success) return null;
        var parts = match.Groups["main"].Value.Split('.');
        if (parts.All(part => part.All(c => c == '0'))) return null;
        var count = parts.Length;
        while (count > 2 && parts[count - 1].All(c => c == '0')) count--;
        var core = string.Join(".", parts, 0, count);
        var pre = match.Groups["pre"];
        return pre.Success ? core + "-" + pre.Value.ToLowerInvariant() : core;
    }

    internal static string? NormalizeRelease(LaunchProject project, string? tag) => Normalize(
        project.Id == "baah" && tag?.StartsWith("BAAH", StringComparison.OrdinalIgnoreCase) == true ? tag[4..] : tag);

    private static bool IsEntrySubdirectory(string name) =>
        name.Equals("bin", StringComparison.OrdinalIgnoreCase)
        || name.Equals("maafw", StringComparison.OrdinalIgnoreCase)
        || name.Equals("runtime", StringComparison.OrdinalIgnoreCase);

    private static ScriptInstalledVersion? ReadTextVersion(string root, string name) =>
        VersionFrom(ReadSmallText(Path.Combine(root, name)), name);

    private static ScriptInstalledVersion? ReadPythonVersion(string root, string name)
    {
        var source = ReadSmallText(Path.Combine(root, name));
        return source is null ? null : VersionFrom(PythonVersion.Match(source).Groups[1].Value, name);
    }

    private static ScriptInstalledVersion? ReadOkVersion(string root, string appName)
    {
        var relative = $"data/apps/{appName}/app.json";
        return ReadJsonVersion(root, relative, json =>
        {
            if (!appName.Equals(StringProperty(json, "name"), StringComparison.OrdinalIgnoreCase)
                || json.TryGetProperty("current_version_missing", out var missing) && missing.ValueKind == JsonValueKind.True)
                return null;

            var raw = StringProperty(json, "current_version");
            if (VersionFrom(raw, relative) is { } version) return version;
            // 未打标签的版本可能以 Git 提交号记录。可以显示，但不把提交号当语义版本比较。
            return raw is { Length: >= 7 and <= 40 } && raw.All(Uri.IsHexDigit)
                ? new ScriptInstalledVersion(raw, relative, CanCompare: false) : null;
        });
    }

    private static ScriptInstalledVersion? ReadMaaVersion(LaunchProject project, string root)
    {
        foreach (var relative in MaaManifests)
        {
            var version = ReadJsonVersion(root, relative, json =>
            {
                var rid = StringProperty(json, "mirrorchyan_rid");
                var name = StringProperty(json, "name");
                // RID 和名称可能不同。至少匹配一个，或确认清单指向该项目的仓库。
                if (!MatchesName(project, rid) && !MatchesName(project, name)
                    && !MatchesName(project, StringProperty(json, "label"))
                    && !MatchesRepository(project, StringProperty(json, "github"))) return null;
                return VersionFrom(StringProperty(json, "version"), relative);
            });
            if (version is not null) return version;
        }
        return null;
    }

    private static ScriptInstalledVersion? ReadExecutable(LaunchProject project, string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            if (!MatchesName(project, info.ProductName) && !MatchesName(project, info.FileDescription)
                && !MatchesName(project, Path.GetFileNameWithoutExtension(info.OriginalFilename)))
                return null;

            return VersionFrom(info.ProductVersion, "程序属性") ?? VersionFrom(info.FileVersion, "程序属性");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (ex is not (FileNotFoundException or DirectoryNotFoundException))
                FailureLog.Write("script-version.read-executable", ex, level: FailureLog.Level.Warning);
            return null;
        }
    }

    private static bool MatchesName(LaunchProject project, string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        var key = Key(candidate);
        // 避免将共享的 MaaPiCli 等前端文件信息当作项目版本。
        return key.Length > 0 && (key == Key(project.Id) || key == Key(project.Name)
            || key == Key(RepositoryName(project.Source) ?? "")
            || project.Id == "man" && key == "maaautonaruto"
            || project.Id == "sra" && key == "starrailassistant"
            || OkApplications.TryGetValue(project.Id, out var appName) && key == Key(appName)
            || (key is not ("maapicli" or "mfaavalonia" or "mxu" or "mfw")
                && project.Entries.Any(entry => key == Key(Path.GetFileNameWithoutExtension(entry)))));
    }

    private static bool MatchesRepository(LaunchProject project, string? candidate) =>
        RepositoryName(candidate) is { } repo && MatchesName(project, repo);

    private static string? RepositoryName(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host == "github.com"
            ? uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1)
            : null;

    private static ScriptInstalledVersion? ReadFolderVersion(LaunchProject project, string root)
    {
        var name = Path.GetFileName(root);
        if (project.Id == "baah" && name.StartsWith("BAAH", StringComparison.OrdinalIgnoreCase)
            && VersionFrom(name[4..], "目录名，仅供参考") is { } baah)
            return baah with { CanCompare = false };

        var match = FolderVersion.Match(name);
        if (!match.Success || match.NextMatch().Success) return null;
        var prefix = FolderPlatform.Replace(name[..match.Index].TrimEnd(' ', '-', '_'), "");
        if (!MatchesName(project, prefix)
            && !(project.Id == OneDragonInstallation.ProjectId && Key(prefix) == "zenlesszonezeroonedragon")) return null;
        var version = match.Groups["version"].Value;
        return Normalize(version) is null ? null : new(version, "目录名，仅供参考", CanCompare: false);
    }

    private static string Key(string value) => new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static ScriptInstalledVersion? VersionFrom(string? raw, string origin) =>
        Normalize(raw) is not null ? new(raw!.Trim(), origin) : null;

    private static string? StringProperty(JsonElement json, string name) =>
        json.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    private static ScriptInstalledVersion? ReadJsonVersion(string root, string name, Func<JsonElement, ScriptInstalledVersion?> read)
    {
        var content = ReadSmallText(Path.Combine(root, name));
        if (content is null) return null;
        try
        {
            using var document = JsonDocument.Parse(content, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
            return document.RootElement.ValueKind == JsonValueKind.Object ? read(document.RootElement) : null;
        }
        catch (JsonException error)
        {
            FailureLog.Write("script-version.parse-manifest", error, level: FailureLog.Level.Warning);
            return null;
        }
    }

    private static string? ReadSmallText(string path)
    {
        const int limit = 512 * 1024;
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var size = stream.Length;
            if (size > limit)
            {
                FailureLog.Write("script-version.file-limit", level: FailureLog.Level.Warning);
                return null;
            }
            using var reader = new StreamReader(stream);
            var buffer = new char[(int)size + 1];
            var count = reader.ReadBlock(buffer);
            if (count < buffer.Length) return new string(buffer, 0, count);
            FailureLog.Write("script-version.file-grew", level: FailureLog.Level.Warning);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (ex is not (FileNotFoundException or DirectoryNotFoundException))
                FailureLog.Write("script-version.read-file", ex, level: FailureLog.Level.Warning);
            return null;
        }
    }
}
