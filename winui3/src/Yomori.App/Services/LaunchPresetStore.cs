// -*- coding: utf-8 -*-
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>
/// 提供内嵌基线、当前适配版本及每个版本对应的目录画像缓存。
/// </summary>
public static class LaunchPresetStore
{
    /// <summary>csproj 里给这份嵌入资源定死的名字（改一处必须两处一起改）。</summary>
    private const string ResourceName = "Yomori.Presets.launch_presets.json";

    private static readonly Lazy<LaunchPresetLibrary> BuiltIn = new(Load);
    private static LaunchPresetLibrary? _current;

    /// <summary>预设库（读失败时是一份空库，界面退化为"只能手填"，不抛异常）。</summary>
    public static LaunchPresetLibrary Library => Volatile.Read(ref _current) ?? Baseline;
    internal static LaunchPresetLibrary Baseline => BuiltIn.Value;

    internal static void Activate(LaunchPresetLibrary library) => Volatile.Write(ref _current, library);

    /// <summary>识别结果 + 目录画像的会话内缓存：同一路径不重复读盘。</summary>
    private static ConditionalWeakTable<LaunchPresetLibrary,
        ConcurrentDictionary<string, (LaunchResolution Resolution, LauncherProfile Profile)>> _caches = new();

    /// <summary>清缓存（测试用；正常运行不需要）。</summary>
    public static void InvalidateCache() => Interlocked.Exchange(ref _caches, new());

    /// <summary>
    /// 识别一个脚本：先查缓存，未命中则构建画像再交给纯判定层。
    /// 任何 IO 异常都在这里吃掉 —— 选个脚本不该因为目录不可读而报错。
    /// </summary>
    public static (LaunchResolution Resolution, LauncherProfile Profile) Resolve(string? scriptPath,
        LaunchPresetLibrary? library = null)
    {
        var snapshot = library ?? Library;
        var path = (scriptPath ?? string.Empty).Trim().Trim('"');
        if (path.Length == 0)
        {
            var empty = new LauncherProfile();
            return (LaunchPresetResolver.Resolve(snapshot, path, empty), empty);
        }

        var cache = _caches.GetValue(snapshot, _ => new(StringComparer.OrdinalIgnoreCase));
        return cache.GetOrAdd(path, key =>
        {
            var profile = BuildProfile(key, snapshot);
            return (LaunchPresetResolver.Resolve(snapshot, key, profile), profile);
        });
    }

    internal static IReadOnlyList<LogDisplayRule>? FindLogRules(LaunchPresetLibrary library, TaskConfig task)
    {
        var id = task.ScriptProjectId;
        if (string.IsNullOrEmpty(id))
        {
            var separator = task.LaunchPresetId.IndexOf(':');
            id = separator > 0 ? task.LaunchPresetId[..separator] : task.ExternalLogPresetId;
        }
        return library.Projects.Find(project => string.Equals(project.Id, id, StringComparison.OrdinalIgnoreCase))?.LogRules;
    }

    /// <summary>
    /// 读目录画像：<c>interface.json</c> 只取三个字段，
    /// 外加 <c>config/maa_pi_config.json</c> 与日志目录的存在性。
    /// 全部是毫秒级的小操作，且失败即降级，不抛。
    /// </summary>
    public static LauncherProfile BuildProfile(string? scriptPath, LaunchPresetLibrary? library = null)
    {
        var snapshot = library ?? Library;
        var profile = new LauncherProfile();
        var directory = DirectoryOf(scriptPath);
        if (directory.Length == 0)
        {
            return profile;
        }

        profile.ExeDirectory = directory;

        try
        {
            // interface.json 一般在 exe 同目录；少数项目把 exe 放在 bin/ 下，所以再看一层父目录。
            foreach (var candidate in new[] { directory, Path.GetDirectoryName(directory) ?? string.Empty })
            {
                if (candidate.Length == 0)
                {
                    continue;
                }

                var jsonPath = Path.Combine(candidate, "interface.json");
                if (TryReadInterfaceJson(jsonPath, profile)) break;
            }

            profile.HasPiConfig = File.Exists(Path.Combine(directory, "config", "maa_pi_config.json"));
            if (profile.HasPiConfig)
            {
                profile.PresentRelativeFiles.Add("config/maa_pi_config.json");
            }

            // 日志目录候选：命中即记绝对路径，一个都没有就留空（不启用外部日志）
            foreach (var name in new[] { "debug", "logs", "log" })
            {
                var logDir = Path.Combine(directory, name);
                if (Directory.Exists(logDir))
                {
                    profile.LogDirectories.Add(logDir);
                }
            }

            foreach (var required in snapshot.Projects.SelectMany(project => project.Commands)
                .Concat(snapshot.Frontends.SelectMany(frontend => frontend.Commands))
                .Select(command => command.RequiresFile).Where(name => name.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var full = Path.Combine(directory, required.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(full)) profile.PresentRelativeFiles.Add(LauncherProfile.NormalizeRelative(required));
            }

            // 预设里出现过的所有相对目录一次探完，交给判定层按各自顺序挑 ——
            // 判定层不能读盘，否则 Models 就进不了冒烟工程。
            foreach (var name in CandidateLogDirs(snapshot))
            {
                var full = Path.Combine(directory, name.Replace('/', Path.DirectorySeparatorChar));
                if (Directory.Exists(full))
                {
                    profile.ExistingRelativeDirs.Add(LauncherProfile.NormalizeRelative(name));
                }
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("launch-preset.build-profile", error, level: FailureLog.Level.Warning);
        }

        return profile;
    }

    /// <summary>
    /// 预设里出现过的全部日志目录（去重、保留原写法）。
    ///
    /// <para>为什么要先收集再一次性探测：判定层（Models）不能读盘，只能查
    /// <see cref="LauncherProfile.ExistingRelativeDirs"/>；而每个项目想看的目录不同
    /// （MFAAvalonia 先 logs 后 debug、三月七只要 logs），所以存在性必须按"全集"预先探好，
    /// 由判定层按各自顺序挑。</para>
    /// </summary>
    private static HashSet<string> CandidateLogDirs(LaunchPresetLibrary library)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(LaunchLogPreset? preset)
        {
            if (preset is null)
            {
                return;
            }

            foreach (var dir in preset.Dirs)
            {
                var text = (dir ?? string.Empty).Trim();
                if (text.Length > 0)
                {
                    result.Add(text);
                }
            }
        }

        foreach (var frontend in library.Frontends)
        {
            Add(frontend.Log);
        }

        foreach (var project in library.Projects)
        {
            Add(project.Log);
        }

        foreach (var entry in library.LogsByEntry)
        {
            Add(entry.Log);
        }

        return result;
    }

    private static bool TryReadInterfaceJson(string jsonPath, LauncherProfile profile)
    {
        try
        {
            var info = new FileInfo(jsonPath);
            var length = info.Length;
            profile.HasInterfaceJson = true;
            if (length > 256 * 1024)
            {
                FailureLog.Write("launch-preset.interface-oversize", level: FailureLog.Level.Warning);
                return true;
            }

            using var stream = File.OpenRead(jsonPath);
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                FailureLog.Write("launch-preset.interface-invalid", level: FailureLog.Level.Warning);
                return true;
            }

            if (root.TryGetProperty("mirrorchyan_rid", out var rid) && rid.ValueKind == JsonValueKind.String)
            {
                profile.MirrorchyanRid = (rid.GetString() ?? string.Empty).Trim();
            }

            if (root.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
            {
                profile.InterfaceName = (name.GetString() ?? string.Empty).Trim();
            }
        }
        catch (Exception error) when (!profile.HasInterfaceJson && error is (FileNotFoundException or DirectoryNotFoundException))
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.launch-preset-store.try-read-interface.b10ee4ad", handledRoute: true);
            return false;
        }
        catch (Exception error)
        {
            FailureLog.Write("launch-preset.read-interface", error, level: FailureLog.Level.Warning);
        }
        return profile.HasInterfaceJson;
    }

    private static string DirectoryOf(string? scriptPath)
    {
        var path = (scriptPath ?? string.Empty).Trim().Trim('"');
        if (path.Length == 0)
        {
            return string.Empty;
        }

        try
        {
            var dir = OneDragonInstallation.GetSourceRoot(path) ?? Path.GetDirectoryName(path);
            return dir is null ? string.Empty : Path.GetFullPath(dir);
        }
        catch (Exception error)
        {
            FailureLog.Write("launch-preset.resolve-directory", error, level: FailureLog.Level.Warning);
            return string.Empty;
        }
    }

    private static LaunchPresetLibrary Load()
    {
        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName);
            if (stream is null)
            {
                FailureLog.Write("launch-preset.built-in-missing");
                return new LaunchPresetLibrary();
            }

            using var reader = new StreamReader(stream);
            var json = reader.ReadToEnd();
            var library = JsonSerializer.Deserialize<LaunchPresetLibrary>(json,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (library is not null)
            {
                foreach (var project in library.Projects)
                foreach (var rule in project.LogRules)
                    rule.Compile();
                return library;
            }
            FailureLog.Write("launch-preset.built-in-empty");
            return new LaunchPresetLibrary();
        }
        catch (Exception error)
        {
            FailureLog.Write("launch-preset.load-built-in", error);
            return new LaunchPresetLibrary();
        }
    }
}
