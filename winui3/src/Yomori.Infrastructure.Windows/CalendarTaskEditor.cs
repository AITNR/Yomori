using System.Text.Json;
using Yomori.Contracts;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Backend.Windows;

public sealed partial class LocalCalendar
{
    // The caller owns the Host writer gate and has journaled the operation digest.
    public string? ApplyTaskEdit(Command command, DateOnly day)
    {
        if (!TaskEditorWire.ValidEnvelope(command) || command.TaskEdit is not { } edit || config.Version != command.Version)
            throw new InvalidOperationException("请核对后台配置及任务编辑范围。");
        using var profile = config.PinCurrent();
        var before = Read();
        var revision = before.Revision;
        if (revision != command.Revision) throw new InvalidOperationException("保存冲突，日历已变化。");
        var target = command.Target;
        var undo = UndoAt(revision);
        var configPath = Path.Combine(_directory, "config.json");
        var calendarPath = Path.Combine(_directory, CalendarImport.CalendarFileName);
        string Backup()
        {
            var root = Path.Combine(_directory, "backups");
            Workspace.CheckPath(root);
            Workspace.CheckPath(Path.Combine(root, "calendar-import"));
            return CalendarImport.Backup(configPath, Path.Combine(_directory, CalendarImport.LegacyCalendarFileName),
                calendarPath, Path.Combine(root, "calendar-import"), DateTimeOffset.Now);
        }
        try
        {
            switch (edit.Kind)
            {
                case "rules":
                    var rules = TaskEditorWire.Unpack<CalendarDocument>(edit.Data!);
                    if (rules.Revision != revision || rules.SchemaVersion != 2 || rules.Library is not { Count: 0 } ||
                        rules.Runs is not { Count: 0 } || rules.CalendarMode || rules.Migrated || rules.Daily == null ||
                        rules.Week == null || rules.Days == null || rules.Bindings == null)
                        throw new InvalidOperationException("排期内容不完整或包含无关数据。");
                    ValidateEditorRules(before, rules);
                    rules.Normalize();
                    rules.CalendarMode = before.CalendarMode;
                    rules.Migrated = before.Migrated;
                    rules.Library = before.Library;
                    if (SameEditorRules(before, rules)) throw new InvalidOperationException("排期没有变化。");
                    Persist(rules, revision);
                    break;
                case "save":
                case "save-replay-assets":
                case "archive":
                case "unarchive":
                case "delete":
                case "replace":
                    var library = new TaskLibrarySession(_store, revision);
                    switch (edit.Kind)
                    {
                        case "save":
                        case "save-replay-assets":
                            var bundle = edit.Kind == "save-replay-assets"
                                ? TaskEditorWire.Unpack<ReplaySubmission<TaskConfig>>(edit.Data!) : null;
                            var task = bundle == null ? TaskEditorWire.Unpack<TaskConfig>(edit.Data!) : bundle.Task;
                            if (string.IsNullOrWhiteSpace(task.Name) || task.IsLegacyMasTask || !task.IsScriptTask ||
                                task.Subtasks == null || task.Subtasks.Any(s => s == null || string.IsNullOrWhiteSpace(s.Id)) ||
                                task.Subtasks.GroupBy(s => s.Id, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
                                throw new InvalidOperationException("请核对任务名称、脚本类型和子任务标识。");
                            library.SetSubmittedDraft(target, task);
                            if (!library.IsNew && !library.IsDirty) throw new InvalidOperationException("任务没有变化。");
                            if (bundle == null) library.Save();
                            else SaveReplayAssets(library, bundle, before, undo);
                            target = library.SelectedId;
                            break;
                        case "archive": case "unarchive": library.Archive(target!, edit.Kind == "archive"); break;
                        case "delete": library.Delete(target!); break;
                        case "replace": library.ReplaceReferences(target!, edit.Replacement!); break;
                    }
                    break;
                case "backup":
                    Backup();
                    return null;
                case "restore":
                    var folder = EditorSource(edit.Source!);
                    foreach (string file in new[] { "manifest.json", CalendarImport.CalendarFileName })
                        Workspace.CheckPath(Path.Combine(folder, file));
                    if (string.Equals(folder, _directory, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("请选择独立备份目录。");
                    Backup();
                    if (!OrchestrationBackup.RestoreCalendarV2(folder, calendarPath, revision))
                        throw new InvalidOperationException("恢复冲突，当前修订已变化。");
                    break;
                case "import":
                    var path = EditorSource(edit.Source!);
                    if (!string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase) ||
                        new FileInfo(path).Length > TaskEditorWire.Limit)
                        throw new InvalidOperationException("请选择受支持的本机 JSON 文件。");
                    var choices = TaskEditorWire.Unpack<QueueIdentityDecisions>(edit.Data!);
                    if (choices.Revision != revision || choices.Choices == null || choices.SourceHash != LegacyQueueSource.Capture(path).Digest)
                        throw new InvalidOperationException("历史来源或目标日历已变化。");
                    var scopes = new List<CalendarImportScope> { new("", config.Local) };
                    scopes.AddRange(config.Channels().Select(c => new CalendarImportScope(c.Id, c.Enabled)));
                    var outcome = LegacyQueueRetirement.ImportSelected(path, configPath, _store, scopes, day, revision, choices);
                    if (!outcome.Complete) throw new InvalidOperationException("历史任务未导入，请核对通道及定义映射。");
                    break;
                default: throw new InvalidOperationException("不支持的任务操作。");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException
            or ArgumentException or NullReferenceException or InvalidOperationException or OverflowException)
        {
            if (Revision != revision) throw new IOException("编辑结果待核对。");
            throw new InvalidOperationException("编辑未保存，请核对任务、引用、来源及通道配置。");
        }
        var saved = Revision;
        if (saved == revision) return target;
        if (saved != checked(revision + 1)) throw new IOException("日历修订异常，编辑结果待核对。");
        // Never copy a permission from an old script, child command or binding to a replacement.
        _finishGrants.Clear();
        _grants.Clear();
        _replays.Clear();
        _gameGrants.Clear();
        _stallGrants.Clear();
        before.Runs.Clear();
        undo.Steps.Add(new(command.Operation, before));
        if (undo.Steps.Count > 20) undo.Steps.RemoveAt(0);
        Workspace.Save(UndoPath, new UndoState(saved, undo.Steps));
        return target;
    }

    private static bool SameEditorRules(CalendarDocument before, CalendarDocument after)
    {
        static string Rules(CalendarDocument doc) => JsonSerializer.Serialize(new { doc.Daily, doc.Week, doc.Days, doc.Bindings });
        return Rules(before) == Rules(after);
    }

    private static string EditorSource(string source)
    {
        if (!Path.IsPathFullyQualified(source) || !Path.IsPathRooted(source) || source.Length < 3 || source[1] != ':' ||
            source.IndexOf(':', 2) >= 0 || new DriveInfo(source[..3]).DriveType != DriveType.Fixed)
            throw new InvalidOperationException("请选择本机文件或备份目录。");
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        for (string? part = path; part != null; part = Path.GetDirectoryName(part)) Workspace.CheckPath(part);
        return path;
    }

    private void ValidateEditorRules(CalendarDocument before, CalendarDocument rules)
    {
        var known = before.Library.Select(item => item.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var group in rules.Week.Values.Concat(rules.Days.Values).Append(rules.Daily))
        {
            if (group.Any(s => string.IsNullOrWhiteSpace(s.Id) || s.Queues == null) ||
                group.GroupBy(s => s.Id, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1) ||
                group.Where(s => s.Time != null).GroupBy(s => s.Time).Any(g => g.Count() > 1))
                throw new InvalidDataException();
            foreach (var slot in group)
            {
                if (slot.Queues.GroupBy(q => q.ChannelId, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
                    throw new InvalidDataException();
                foreach (var queue in slot.Queues)
                    if (queue.ChannelId == null || queue.ChannelId.Length > 0 && !config.IsConfiguredChannel(queue.ChannelId) ||
                        CalendarEntryRules.InvalidBeforeConnectWaitCount(queue.Entries) != 0 ||
                        queue.Entries.Any(e => e.TaskId.Length > 0 && !known.Contains(e.TaskId)))
                        throw new InvalidDataException();
            }
        }
        if (rules.Bindings.GroupBy(b => (b.ChannelId, b.TaskId)).Any(g => g.Count() != 1)) throw new InvalidDataException();
        foreach (var binding in rules.Bindings)
            if (!known.Contains(binding.TaskId) || binding.TargetKey != config.BindingTarget(binding.ChannelId))
                throw new InvalidDataException();
    }
}
