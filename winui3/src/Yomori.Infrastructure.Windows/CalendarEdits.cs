using System.Security.Cryptography;
using System.Text.Json;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Backend.Windows;

// Only scheduling edits enter this stack. Claims, notification state, the automatic
// switch and machine settings are never restored from an editing snapshot.
public sealed partial class LocalCalendar
{
    private sealed record UndoItem(Guid Operation, CalendarDocument Before);
    private sealed record UndoState(long Revision, List<UndoItem> Steps);
    private string UndoPath => Path.Combine(_directory, "calendar-undo.json");
    private string ImportPath => Path.Combine(_directory, "import.v2.json");
    private UndoState UndoAt(long revision)
    {
        if (File.Exists(UndoPath))
        {
            var state = Workspace.Load<UndoState>(UndoPath);
            if (state.Revision == revision && state.Steps.Count <= 20) return state;
        }
        return new(revision, []);
    }
    // Snapshot polling only needs the newest operation. Compare the actual bytes, including
    // same-length replacements with preserved timestamps. Edits still load the full stack.
    private (byte[] Digest, long Revision, Guid? Operation)? _undoHead;
    public Guid? LastEdit(long revision)
    {
        var path = UndoPath;
        if (!File.Exists(path)) return null;
        Workspace.CheckPath(path);
        using var stream = File.OpenRead(path);
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(stream, digest);
        if (_undoHead is not { } head || !digest.SequenceEqual(head.Digest))
        {
            stream.Position = 0;
            var state = JsonSerializer.Deserialize<UndoState>(stream) ?? throw new InvalidDataException("撤销记录为空。");
            head = (digest.ToArray(), state.Revision, state.Steps.Count <= 20 ? state.Steps.LastOrDefault()?.Operation : null);
            _undoHead = head;
        }
        return head.Revision == revision ? head.Operation : null;
    }
    public string? Edit(Guid operation, long revision, string method, string? target, string? name,
        string? executable, string? time, bool? enabled, string channel, string? scope, string? fromChannel, int? index, int? destination, int? seconds, string? child, Yomori.Contracts.LogSettings? logOptions = null, string? configVersion = null, string? finishGeneration = null, string? cleanupGeneration = null, Guid observation = default,
        Func<bool>? stillCurrent = null)
    {
        // Versioned desktop requests must still refer to the confirmed channel
        // configuration at the writer. Keep unversioned Control requests compatible.
        using var pinnedProfile = method is ("undo" or "automatic") && configVersion != null
            ? config.PinCurrent() : null;
        if (pinnedProfile != null && configVersion != config.Version)
            throw new InvalidOperationException("通道配置已变化，请重新核对编排。");
        var before = Read();
        if (before.Revision != revision) throw new InvalidOperationException("编排已改变，请刷新。");
        if (method == "task-stall")
        {
            config.CheckCurrent();
            config.CheckChannel(channel);
            var endpoint = _agents?.Require(channel);
            if (enabled != true || name != "confirm-task-stall" || child != null || seconds is not (>= 60 and <= 3600) ||
                channel == "" || observation == Guid.Empty || stallSession(channel)?.Observation != observation || configVersion != config.Version ||
                endpoint == null || cleanupGeneration == null || endpoint.CleanupGeneration != cleanupGeneration || config.AgentReadiness(endpoint) != "ready")
                throw new InvalidOperationException("请重新核对当前通道的画面、代理和静止阈值。");
            var selected = ResolvePaths(before, ScriptDefinition(before, target), channel);
            if (!CanGuard(selected.Task) || !string.Equals(selected.Task.ScriptPath,
                _workspace.ApprovedPath(_workspace.ProgramKey(selected.Task.ScriptPath)), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("请选择等待脚本退出且不含退出清理和界面回放的工作区脚本。");
            if (selected.Task.PreviewStallEnabled && selected.Task.PreviewStallForceStop && selected.Task.PreviewStallSeconds == seconds)
            {
                _stallGrants[(selected.Id, channel)] = new(selected.Version, selected.Task.ScriptPath, seconds.Value,
                    cleanupGeneration, config.Version, observation);
                return selected.Id;
            }
        }
        if (method == "task-game")
        {
            if (enabled != true || name != "confirm-owned-game" || child != null ||
                string.IsNullOrWhiteSpace(executable) || Path.GetFileName(executable) != executable)
                throw new InvalidOperationException("请确认目标程序及清理范围。");
            if (channel.Length != 0)
            {
                config.CheckCurrent();
                config.CheckChannel(channel);
                var agent = _agents?.Require(channel);
                if (agent == null || configVersion != config.Version || cleanupGeneration == null ||
                    agent.CleanupGeneration != cleanupGeneration || config.AgentReadiness(agent) != "ready")
                    throw new InvalidOperationException("请核对通道并连接独立会话中的 Rust 3.2.36 或更高版本工作区代理。");
            }
            var selected = ResolvePaths(before, ScriptDefinition(before, target), channel);
            var script = _workspace.ApprovedPath(_workspace.ProgramKey(selected.Task.ScriptPath));
            if (!string.Equals(script, selected.Task.ScriptPath, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(script, _workspace.ApprovedPath(executable), StringComparison.OrdinalIgnoreCase) ||
                executable.Trim() != executable || executable.IndexOfAny([',', ';', '，', '；', '|']) >= 0)
                throw new InvalidOperationException("请重新核对当前脚本和游戏程序，仅可选择另一个独立程序。");
            // Granting the same saved target to a second channel is not a task edit.
            // Keep the revision and other channels' independent grants intact.
            if (selected.Task.UsesScriptExitCleanup && selected.Task.GameProcess == executable)
            {
                _gameGrants[(selected.Id, channel)] = new(selected.Version, selected.Task.ScriptPath, executable,
                    cleanupGeneration, channel == "" ? null : configVersion);
                return selected.Id;
            }
        }
        var undo = UndoAt(revision);
        before.Runs.Clear();
        string? result = target;
        switch (method)
        {
            case "create-entry":
                config.CheckCurrent();
                if (enabled != true || configVersion != config.Version || string.IsNullOrWhiteSpace(scope))
                    throw new InvalidOperationException("请核对当前规则和通道，确认添加任务。");
                var staged = before.Copy();
                var definition = TaskLibrarySession.NewDefinition(staged, NewTask(name, executable));
                staged.Library.Add(definition);
                ChangeRule(staged, scope, "append-entry", target, definition.Id, channel, null, null, null, null, null);
                result = definition.Id;
                break;
            case "save-task": result = SaveTask(revision, target, name, executable); break;
            case "save-slot": result = SaveSlot(revision, target, name, time, enabled, channel, scope); break;
            case "copy-task":
                var copy = new TaskLibrarySession(_store);
                if (copy.Document.Revision != revision) throw new InvalidOperationException("任务库已改变。");
                copy.Select(target ?? "");
                copy.Duplicate();
                copy.Save();
                result = copy.SelectedId ?? throw new InvalidDataException("未取得副本标识。");
                break;
            case "copy-slot":
                if (enabled != true || string.IsNullOrWhiteSpace(name))
                    throw new InvalidOperationException("请确认复制到哪条规则。");
                var copied = before.Copy();
                var source = Rule(copied, scope) ?? throw new InvalidOperationException("原规则已改变。");
                var duplicate = RequireSlot(source, target).Copy();
                var destinationSlots = Rule(copied, name, create: true)!;
                ValidateTime(destinationSlots, null, time);
                duplicate.Id = Guid.NewGuid().ToString("N");
                duplicate.Time = time;
                destinationSlots.Add(duplicate);
                Persist(copied, revision);
                result = duplicate.Id;
                break;
            case "retime-slot": case "move-slot":
                var doc = before.Copy();
                var slots = Rule(doc, scope) ?? throw new InvalidOperationException("该规则尚未设置。");
                var slot = RequireSlot(slots, target);
                if (method == "retime-slot")
                {
                    if (enabled != true) throw new InvalidOperationException("请确认新的时段安排。");
                    ValidateTime(slots, slot.Id, time);
                    if (slot.Time == time) throw new InvalidOperationException("时刻没有改变。");
                    slot.Time = time;
                }
                else
                {
                    if (destination is not int to || to < 0 || to >= slots.Count || slots.IndexOf(slot) == to)
                        throw new InvalidOperationException("请选择不同的有效位置。");
                    slots.Remove(slot);
                    slots.Insert(to, slot);
                }
                Persist(doc, revision);
                break;
            case "save-child": case "save-replay": case "delete-child": case "move-child": case "timeout": case "replace-monitor-keep": case "replace-monitor": case "wait-mode": case "wait-keep-game": case "task-stall": case "task-game": case "remove-watchdog": case "task-picture": case "task-log": case "arguments":
                EditStep(revision, method, target, child, name, executable, seconds, enabled, destination, logOptions);
                break;
            case "archive-task":
                var archive = new TaskLibrarySession(_store);
                if (archive.Document.Revision != revision || enabled == null ||
                    !archive.Document.Library.Any(t => t.Id == target && t.Archived != enabled.Value))
                    throw new InvalidOperationException("任务已改变或归档状态相同，请刷新任务库。");
                archive.Archive(target!, enabled.Value);
                _scheduler.AdvanceCalendarGeneration(reload: true);
                break;
            case "delete-task":
                var library = new TaskLibrarySession(_store);
                if (library.Document.Revision != revision) throw new InvalidOperationException("任务库已改变。");
                library.Delete(target ?? "");
                break;
            case "delete-slot": case "rest-day": case "reset-rule": case "append-entry":
            case "remove-entry": case "move-entry": case "toggle-queue": case "append-wait": case "edit-wait": case "toggle-entry":
                ChangeRule(before, scope, method, target, name, channel, fromChannel, index, destination, enabled, seconds, stillCurrent);
                break;
            case "queue-finish":
                SetFinish(before, target, scope, channel, name, enabled, configVersion, finishGeneration);
                break;
            case "task-paths": SetPaths(before, target, channel, executable, name, configVersion, enabled); break;
            case "import-calendar": Import(before, target, enabled, configVersion); break;
            case "automatic": SetAutomatic(revision, enabled ?? throw new InvalidOperationException("缺少开关值。")); break;
            case "undo":
                var last = undo.Steps.LastOrDefault();
                if (last == null || last.Operation.ToString("N") != target)
                    throw new InvalidOperationException("可撤销的编辑已改变，请重新确认。");
                var previous = last.Before.Copy();
                previous.Revision = revision;
                previous.CalendarMode = before.CalendarMode;
                previous.Migrated = before.Migrated;
                previous.Runs.Clear();
                foreach (var item in previous.Library)
                {
                    var current = before.Library.SingleOrDefault(t => t.Id == item.Id);
                    // An earlier undo may already have raised a task's version. A
                    // subsequent queue-only undo must not revise that task again.
                    var unchanged = current != null && current.Archived == item.Archived &&
                        current.LegacyId == item.LegacyId &&
                        JsonSerializer.Serialize(current.Task) == JsonSerializer.Serialize(item.Task);
                    item.Version = unchanged ? current!.Version :
                        checked(Math.Max(item.Version, current?.Version ?? 0) + 1);
                }
                Persist(previous, revision, stillCurrent);
                undo.Steps.RemoveAt(undo.Steps.Count - 1);
                break;
            default: throw new InvalidOperationException("无法识别编辑操作。");
        }
        if (method != "queue-finish") _finishGrants.Clear();
        if (method is not ("undo" or "automatic"))
        {
            undo.Steps.Add(new(operation, before));
            if (undo.Steps.Count > 20) undo.Steps.RemoveAt(0);
        }
        if (method is "undo" or "import-calendar") _replays.Clear();
        else _replays.RemoveWhere(g => g.Task == target);
        if (method is "undo" or "import-calendar") _grants.Clear();
        else if (method is "arguments" or "save-task" or "archive-task" or "delete-task" or "save-child" or "save-replay" or "delete-child" or "move-child" or "task-paths" or "timeout" or "replace-monitor-keep" or "replace-monitor" or "wait-mode" or "wait-keep-game" or "task-game" or "task-stall" or "remove-watchdog" or "task-picture" or "task-log")
            _grants.RemoveWhere(g => g.Task == target);
        // If interrupted here, a mismatched stack cannot overwrite the newer calendar.
        Workspace.Save(UndoPath, new UndoState(checked(revision + 1), undo.Steps));
        if (method is "undo" or "import-calendar") _stallGrants.Clear();
        else foreach (var key in _stallGrants.Keys.Where(k => k.Task == target).ToArray()) _stallGrants.Remove(key);
        if (method == "task-stall")
        {
            var saved = Read();
            var item = ResolvePaths(saved, saved.Library.Single(t => t.Id == target), channel);
            if (saved.Revision != revision + 1 || !item.Task.PreviewStallEnabled || !item.Task.PreviewStallForceStop ||
                item.Task.PreviewStallSeconds != seconds || stallSession(channel)?.Observation != observation)
                throw new InvalidDataException("任务或画面已改变，请重新授权。");
            _stallGrants[(item.Id, channel)] = new(item.Version, item.Task.ScriptPath, seconds!.Value, cleanupGeneration!, config.Version, observation);
        }
        if (method is "undo" or "import-calendar") _gameGrants.Clear();
        else if (target != null && method is ("task-paths" or "task-game")) RevokeGames(key => key.Task == target);
        if (method == "task-game")
        {
            var saved = Read();
            var item = ResolvePaths(saved, saved.Library.Single(t => t.Id == target), channel);
            if (saved.Revision != revision + 1 || item.Task.GameProcess != executable || !item.Task.UsesScriptExitCleanup)
                throw new InvalidDataException("目标配置已变化，请重新核对。");
            _gameGrants[(item.Id, channel)] = new(item.Version, item.Task.ScriptPath, executable!,
                cleanupGeneration, channel == "" ? null : configVersion);
        }
        return result;
    }
    public (string Digest, int Tasks, int Slots, string[] Channels) PreviewImport()
    {
        var (digest, doc) = ReadImport();
        return (digest, doc.Library.Count, AllSlots(doc).Count(), ImportChannels(doc));
    }
    private static IEnumerable<CalendarSlot> AllSlots(CalendarDocument doc) =>
        doc.Daily.Concat(doc.Week.Values.SelectMany(x => x)).Concat(doc.Days.Values.SelectMany(x => x));
    private static string[] ImportChannels(CalendarDocument doc) => AllSlots(doc).SelectMany(s => s.Queues)
        .Select(q => q.ChannelId).Where(id => id.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
    private (string, CalendarDocument) ReadImport()
    {
        Workspace.CheckPath(ImportPath);
        if (!File.Exists(ImportPath)) throw new InvalidOperationException("请先将 V2 副本放入工作区，命名为 import.v2.json。");
        using var source = new FileStream(ImportPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (source.Length is < 2 or > 4194304) throw new InvalidOperationException("导入副本大小无效，最多支持 4 MiB。");
        var digest = Convert.ToHexString(SHA256.HashData(source));
        CalendarDocument doc;
        try { doc = new CalendarStore(ImportPath).Read(); }
        catch (Exception e) when (e is InvalidDataException or JsonException)
        { throw new InvalidOperationException("不是有效的 V2 日历，未写入工作区。", e); }
        var ids = doc.Library.Select(t => t.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (ids.Count != doc.Library.Count || ids.Count == 0 || doc.Bindings.Count != 0 ||
            doc.Library.Any(t => t.Id.Length > 160 || t.Task.Name.Length > 120) ||
            AllSlots(doc).Any(s => s.Id.Length > 160 || s.Queues.Count == 0 ||
                s.Queues.Select(q => q.ChannelId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != s.Queues.Count ||
                s.Queues.Any(q => q.Finish != "keep" || CalendarEntryRules.InvalidBeforeConnectWaitCount(q.Entries) != 0 ||
                    q.Entries.Any(e => e.TaskId.Length != 0 && !ids.Contains(e.TaskId)))) ||
            doc.Week.Values.Concat(doc.Days.Values).Append(doc.Daily).Any(group =>
                group.Select(s => s.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != group.Count))
            throw new InvalidOperationException("请核对 V2 任务引用、等待位置和重复通道。只支持保留连接且没有绑定的副本。");
        config.CheckCurrent();
        foreach (var channel in ImportChannels(doc))
            if (channel.Length > 64 || !config.IsConfiguredChannel(channel))
                throw new InvalidOperationException("副本中的通道未配置或标识不唯一，请核对当前工作区通道，不会自动匹配账户。");
        foreach (var definition in doc.Library)
        {
            var path = definition.Task.ScriptPath;
            var installed = _workspace.ProgramPath(_workspace.ProgramKey(path));
            if (path != Path.GetFileName(path) && !string.Equals(path, installed, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("导入前请在副本内明确指定工作区程序文件名，不自动替换原路径。");
            definition.Task.ScriptPath = installed;
            foreach (var child in definition.Task.Subtasks.Where(c => c.Kind == SubtaskConfig.ScriptKind))
            {
                var file = _workspace.ProgramPath(_workspace.ProgramKey(child.ScriptPath));
                if (child.ScriptPath != Path.GetFileName(child.ScriptPath) && !string.Equals(file, child.ScriptPath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("请在副本中核对工作区子任务程序路径。");
                child.ScriptPath = file;
            }
        }
        return (digest, doc);
    }
    private void Import(CalendarDocument before, string? expected, bool? confirmed, string? version)
    {
        if (before.Library.Count != 0 || before.Daily.Count != 0 || before.Week.Count != 0 || before.Days.Count != 0 ||
            before.Bindings.Count != 0 || before.CalendarMode || Read().Runs.Count > 0)
            throw new InvalidOperationException("仅允许导入到未启用日历的空工作区。");
        var (digest, doc) = ReadImport();
        if (digest != expected) throw new InvalidOperationException("副本已更改，请重新预览。");
        if (ImportChannels(doc).Length > 0 && (confirmed != true || version != config.Version))
            throw new InvalidOperationException("通道配置已改变或未确认，请重新预览目标。");
        doc.CalendarMode = false;
        doc.Migrated = before.Migrated;
        doc.Runs.Clear();
        doc.Revision = before.Revision;
        Persist(doc, before.Revision);
    }
}
