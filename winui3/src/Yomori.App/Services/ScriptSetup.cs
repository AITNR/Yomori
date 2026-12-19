using System.Security.Cryptography;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

// This contract deliberately contains no paths, command lines, URLs or enable/start switches.
internal sealed record ScriptRequest(string Action, string? ProjectId, string? ChannelId, string? TaskRef,
    string? EntryId, string? PresetId, string? Confirmation, string? OperationId)
{
    internal static ScriptRequest Parse(string tool, JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object) throw new ArgumentException();
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in args.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String || property.Value.GetString() is not { Length: > 0 and <= 256 } value
                || value.Trim() != value || value.Any(char.IsControl) || !fields.TryAdd(property.Name, value))
                throw new ArgumentException();
        }
        string? Read(string key) => fields.Remove(key, out var value) ? value : null;
        string Need(string key) => Read(key) ?? throw new ArgumentException();
        var action = Need("action");
        var request = (tool, action) switch
        {
            ("yomori_scripts", "catalog") => new ScriptRequest(action, Read("projectId"), null, null, null, null, null, null),
            ("yomori_scripts", "installed") => new ScriptRequest(action, Read("projectId"), Read("channelId"), null, null, null, null, null),
            ("yomori_scripts", "inspect") or ("yomori_script_package", "cancel") =>
                new ScriptRequest(action, null, null, null, null, null, null, Need("operationId")),
            ("yomori_script_package", "import_preview") => new ScriptRequest(action, Need("projectId"), null,
                null, null, null, null, null),
            ("yomori_script_package", "import") => new ScriptRequest(action, Need("projectId"), null,
                null, null, null, Need("confirmation"), null),
            ("yomori_script_package", "download" or "update") => new ScriptRequest(action, Need("projectId"), null,
                null, action == "update" ? Need("entryId") : null, null, Read("confirmation"), null),
            ("yomori_script_task", "create" or "update") => new ScriptRequest(action, Need("projectId"), Need("channelId"),
                action == "update" ? Need("taskRef") : null, Need("entryId"), Read("presetId"), Read("confirmation"), null),
            _ => throw new ArgumentException(),
        };
        if (fields.Count != 0) throw new ArgumentException();
        return request;
    }
}

// Accessed on the UI dispatcher only. Confirmation is one-use, not a permission substitute.
internal sealed class ScriptConfirmations
{
    private readonly Dictionary<string, (string Digest, long Expires)> _pending = new();
    public string Issue(string digest)
    {
        if (_pending.Count >= 32) _pending.Remove(_pending.Keys.First());
        var id = Guid.NewGuid().ToString("N");
        _pending.Add(id, (digest, Environment.TickCount64 + 120_000));
        return id;
    }
    public bool Consume(string id, string digest) => _pending.Remove(id, out var pending)
        && pending.Expires > Environment.TickCount64 && pending.Digest == digest;
}

internal static class ScriptSetup
{
    internal static string LegacyTaskRef(int index, TaskConfig task)
    {
        var copy = task.Clone();
        copy.McpTaskId = null;
        return Digest(new { index, task = copy });
    }

    internal static string Digest(object value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    internal static string EntryType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".cmd" or ".bat" => "wrapper",
        ".py" => "source",
        ".exe" => "executable",
        _ => "unknown",
    };

    internal static TaskConfig NewScript(LaunchProject project, string channelId) => new()
    {
        Enabled = false, TaskKind = TaskKinds.Script, Name = project.Name, ScriptProjectId = project.Id,
        ChannelId = channelId, TimeoutMinutes = 30, TimeoutAction = TimeoutActions.KillAndContinue,
        WaitMode = WaitModes.DirectProcess, ConcurrentPolicy = ConcurrentPolicies.WaitAll,
    };

    internal static void Bind(TaskConfig task, string path, LaunchChoice? choice, LaunchLogPlan? log, int rev)
    {
        var first = task.ScriptPath.Length == 0;
        task.ScriptPath = path;
        if (choice is not null)
            LaunchPresetResolver.Apply(choice, task, applyRecommended: true, log, rev);
        else if (first || task.ExternalLogPresetId.Length > 0)
            LaunchPresetResolver.ApplyLog(task, log, rev, clearMissingDirectory: true);
    }

    internal sealed record Entry(string Id, string Path, string? Version, bool Managed, List<LaunchChoice> Choices,
        LaunchLogPlan? Log)
    {
        public object Describe() => new
        {
            entryId = Id, file = System.IO.Path.GetFileName(Path), version = Version, managed = Managed,
            presets = Choices.Select(c => new { presetId = c.Key, label = c.Summary, primary = c.Primary }),
            needsManualSetup = Choices.Count == 0,
        };
    }

    // Display only: a wrapper name does not authorize an entry, preset or settings adapter.
    internal static object? ProjectHint(LaunchPresetLibrary library, TaskConfig task)
    {
        if (!string.IsNullOrEmpty(task.ScriptProjectId)) return null;
        var leaf = Path.GetFileName(task.ScriptPath);
        var words = Path.GetFileNameWithoutExtension(leaf).Split(['-', '_', '.', ' ', '(', ')'], StringSplitOptions.RemoveEmptyEntries);
        var possible = library.Projects.Where(p => p.Entries.Contains(leaf, StringComparer.OrdinalIgnoreCase)
            || (p.Id.Length >= 3 && words.Contains(p.Id, StringComparer.OrdinalIgnoreCase))
            || (p.Game.Length >= 2 && task.Name.Contains(p.Game, StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
        return possible is [var project] ? new { project_id = project.Id, game = project.Game, script = project.Name,
            basis = "display_name_or_filename", verified = false } : null;
    }

    internal static object Readiness(LaunchProject project, Entry entry)
    {
        var adapters = ManagedScriptSettings.Adapters.Where(a => a.Script == project.Id && a.Version == entry.Version
            && entry.Choices.Any(c => a.Presets.Contains(c.Key))).ToArray();
        return new { installed = true, initialized = "unknown", game_configured = "unknown", runnable = "unknown",
            supports_settings = adapters.Length > 0, supports_daily = "unknown", session_access = "unknown",
            needs_manual_setup = entry.Choices.Count == 0 ? "yes" : "unknown",
            available_presets = entry.Choices.Select(c => c.Key).ToArray(), available_tasks = Array.Empty<string>(),
            task_discovery = "unknown", settings_fields = adapters.Select(a => a.Field).ToArray(),
            next = adapters.Length > 0 ? "query_enrolled_settings" : "verify_in_target_session",
            checks = new[] { "first_launch", "runtime", "game_path", "session_access", "login", "daily_task_contents" },
            blockers = entry.Choices.Count == 0 ? new[] { "manual_setup_required" } : Array.Empty<string>() };
    }

    internal static bool LocalPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)
            || path.Contains('%') || path.AsSpan(2).Contains(':')) return false;
        var full = Path.GetFullPath(path);
        if (!string.Equals(path, full, StringComparison.OrdinalIgnoreCase)
            || new DriveInfo(Path.GetPathRoot(full)!).DriveType != DriveType.Fixed) return false;
        for (string? p = full; p is not null; p = Path.GetDirectoryName(p))
        {
            try { if (File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint)) return false; }
            catch (FileNotFoundException) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.script-setup.local-path.951a01ea", handledRoute: true);
            }
            catch (DirectoryNotFoundException) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.script-setup.local-path.b96a1b31", handledRoute: true);
            }
        }
        return true;
    }

    // Never use a project ID as a path segment. A managed folder represents one installation.
    internal static string Folder(string root, LaunchProject project) => Path.Combine(root, Digest(project.Id));

    internal static IEnumerable<Entry> Entries(LaunchPresetLibrary library, LaunchProject project,
        string root, IEnumerable<string> boundPaths)
    {
        var folder = Folder(root, project);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (LocalPath(folder) && Directory.Exists(folder))
        {
            foreach (var entry in ScriptPackageService.FindEntries(project, folder, true, library: library))
                paths.Add(entry);
        }
        foreach (var path in boundPaths)
        {
            if (EntryType(path) != "executable" || !LocalPath(path) || !File.Exists(path)) continue;
            if (ScriptPackageService.FindEntries(project, Path.GetDirectoryName(path)!, false, library: library)
                .Contains(path, StringComparer.OrdinalIgnoreCase)) paths.Add(path);
        }
        foreach (var path in paths.Order(StringComparer.OrdinalIgnoreCase))
        {
            if (EntryType(path) != "executable" || !LocalPath(path) || !ScriptPackageService.IsWindowsExecutable(path)) continue;
            if (project.Id == OneDragonInstallation.ProjectId && Path.GetFileName(path).Equals(
                    OneDragonInstallation.SourceLauncher, StringComparison.OrdinalIgnoreCase)) continue;
            var profile = LaunchPresetStore.BuildProfile(path, library);
            var resolved = LaunchPresetResolver.ForProject(library, project, path);
            var choices = LaunchPresetResolver.BuildChoices(resolved, profile, out _).Where(c => c.Verified).ToList();
            var log = LaunchPresetResolver.ResolveLog(library, resolved, profile, path, useKnownLogLocation: true);
            var info = new FileInfo(path);
            var version = ScriptInstalledVersion.Read(project, path)?.Value;
            var id = Digest(new { project.Id, library.Rev, path, info.Length, info.LastWriteTimeUtc, version });
            yield return new Entry(id, path, version, path.StartsWith(folder + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase), choices, log);
        }
    }

    // Keep object identity: page bindings and earlier undo operations hold references.
    internal static void CopyBinding(TaskConfig from, TaskConfig to)
    {
        to.ScriptProjectId = from.ScriptProjectId;
        to.ScriptPath = from.ScriptPath;
        to.UseArgs = from.UseArgs;
        to.Args = from.Args;
        to.LaunchPresetId = from.LaunchPresetId;
        to.LaunchPresetRev = from.LaunchPresetRev;
        to.TimeoutMinutes = from.TimeoutMinutes;
        to.WaitMode = from.WaitMode;
        to.WindowProcessKeyword = from.WindowProcessKeyword;
        to.WindowKeywords = new(from.WindowKeywords);
        to.ProcessKeywords = new(from.ProcessKeywords);
        to.LauncherProcess = from.LauncherProcess;
        to.MainProcess = from.MainProcess;
        to.GameProcess = from.GameProcess;
        to.CleanupPresetId = from.CleanupPresetId;
        to.CleanupRev = from.CleanupRev;
        to.ExternalLogEnabled = from.ExternalLogEnabled;
        to.ExternalLogPath = from.ExternalLogPath;
        to.ExternalLogPattern = from.ExternalLogPattern;
        to.ExternalLogEncoding = from.ExternalLogEncoding;
        to.ExternalLogFollowTail = from.ExternalLogFollowTail;
        to.ExternalLogRecursive = from.ExternalLogRecursive;
        to.ExternalLogKeywords = new(from.ExternalLogKeywords);
        to.ExternalLogPresetId = from.ExternalLogPresetId;
        to.ExternalLogRev = from.ExternalLogRev;
    }

    internal static bool SaveEdit(IList<TaskConfig> tasks, IReadOnlyList<RdpChannel> channels,
        TaskConfig? current, TaskConfig draft, Func<bool> save, out Func<bool> undo)
    {
        undo = () => false;
        var before = current?.Clone();
        var orders = tasks.Select(t => (Task: t, t.Order)).ToArray();
        TaskConfig? finish = null;
        var saved = false;
        try
        {
            if (current is null)
            {
                draft.Order = tasks.Count + 1;
                tasks.Add(draft);
                finish = TaskScopePlanner.EnsureFinishTask(tasks, draft.ChannelId, channels);
            }
            else CopyBinding(draft, current);
            saved = save();
        }
        finally
        {
            if (!saved)
            {
                if (finish is not null) tasks.Remove(finish);
                if (current is null) tasks.Remove(draft);
                else CopyBinding(before!, current);
                foreach (var item in orders) item.Task.Order = item.Order;
            }
        }
        if (!saved) return false;
        var originalFinish = finish is null ? null : Digest(finish);
        undo = () =>
        {
            var target = current ?? draft;
            var index = tasks.IndexOf(target);
            if (index < 0) return true;
            var previous = target.Clone();
            var undoOrders = tasks.Select(t => (Task: t, t.Order)).ToArray();
            var finishIndex = finish is null ? -1 : tasks.IndexOf(finish);
            if (current is not null) CopyBinding(before!, current);
            else
            {
                tasks.RemoveAt(index);
                if (finish is not null && finishIndex >= 0 && Digest(finish) == originalFinish &&
                    !tasks.Any(t => t != finish && t.ChannelId == finish.ChannelId)) tasks.Remove(finish);
            }
            if (save()) return true;
            if (current is null) tasks.Insert(index, draft);
            else CopyBinding(previous, current);
            if (finishIndex >= 0 && !tasks.Contains(finish!)) tasks.Insert(finishIndex, finish!);
            foreach (var item in undoOrders) item.Task.Order = item.Order;
            return false;
        };
        return true;
    }
}
