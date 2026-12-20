using System.Security.Cryptography;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

internal sealed record ScriptRequest(string Action, string? ProjectId, string? ChannelId, string? TaskRef,
    string? TaskId, string? EntryId, string? PresetId, string? OperationId, string? Path,
    string? Name, string? Args, bool? Enabled)
{
    internal static ScriptRequest Parse(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object) throw new ArgumentException();
        string? Str(string key, int maxLen = 256)
        {
            if (!args.TryGetProperty(key, out var v) || v.ValueKind == JsonValueKind.Null) return null;
            if (v.ValueKind != JsonValueKind.String) throw new ArgumentException();
            var text = v.GetString()?.Trim();
            if (string.IsNullOrEmpty(text) || text.Length > maxLen || text.Any(char.IsControl)) throw new ArgumentException();
            return text;
        }
        bool? Bool(string key)
        {
            if (!args.TryGetProperty(key, out var v) || v.ValueKind == JsonValueKind.Null) return null;
            if (v.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new ArgumentException();
            return v.GetBoolean();
        }
        string Need(string key, int maxLen = 256) => Str(key, maxLen) ?? throw new ArgumentException();
        var action = Need("action").ToLowerInvariant();
        var projectId = Str("projectId") ?? Str("project_id");
        var channelId = Str("channelId") ?? Str("channel_id") ?? Str("channel");
        var taskRef = Str("taskRef") ?? Str("task_ref");
        var taskId = Str("taskId") ?? Str("task_id");
        var entryId = Str("entryId") ?? Str("entry_id");
        var presetId = Str("presetId") ?? Str("preset_id");
        var operationId = Str("operationId") ?? Str("operation_id");
        var path = Str("path", 1024);
        var name = Str("name", 64);
        var rawArgs = Str("args", 2048);
        var enabled = Bool("enabled");

        return action switch
        {
            "catalog" => new(action, projectId, null, null, null, null, null, null, null, null, null, null),
            "installed" => new(action, projectId, channelId, null, null, null, null, null, null, null, null, null),
            "inspect" or "cancel" => new(action, null, null, null, null, null, null, operationId ?? throw new ArgumentException(), null, null, null, null),
            "download" => new(action, projectId ?? throw new ArgumentException(), null, null, null, null, null, null, null, null, null, null),
            "update" => new(action, projectId ?? throw new ArgumentException(), null, null, null, entryId ?? throw new ArgumentException(), null, null, null, null, null, null),
            "import" => new(action, projectId ?? throw new ArgumentException(), null, null, null, null, null, null, path, null, null, null),
            "task_create" => new(action, projectId ?? throw new ArgumentException(), channelId ?? throw new ArgumentException(),
                null, null, entryId, presetId, null, path, name, rawArgs, enabled),
            "task_update" => new(action, projectId ?? throw new ArgumentException(), channelId ?? throw new ArgumentException(),
                taskRef, taskId, entryId, presetId, null, path, name, rawArgs, enabled),
            _ => throw new ArgumentException(),
        };
    }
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

    internal static TaskConfig NewScript(LaunchProject project, string channelId, bool enabled = true) => new()
    {
        McpTaskId = Guid.NewGuid().ToString("N"),
        Enabled = enabled, TaskKind = TaskKinds.Script, Name = project.Name, ScriptProjectId = project.Id,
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
            entryId = Id, file = System.IO.Path.GetFileName(Path), path = Path, version = Version, managed = Managed,
            presets = Choices.Select(c => new { presetId = c.Key, label = c.Summary, primary = c.Primary }),
            needsManualSetup = Choices.Count == 0,
        };
    }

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

    internal static object Readiness(LaunchProject project, Entry entry) => new
    {
        installed = true,
        needs_manual_setup = entry.Choices.Count == 0,
        available_presets = entry.Choices.Select(c => c.Key).ToArray(),
    };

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

    internal static void CopyBinding(TaskConfig from, TaskConfig to)
    {
        to.Name = from.Name;
        to.Enabled = from.Enabled;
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
