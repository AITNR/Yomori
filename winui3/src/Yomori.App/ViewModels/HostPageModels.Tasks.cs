using System.IO;
using System.Runtime.CompilerServices;
using Yomori.Contracts;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

internal sealed partial class HostPageModels : ITaskPage, ICalendarPage
{
    private sealed record TaskBasis(Guid Epoch, long Revision, string Version);
    private readonly ConditionalWeakTable<object, TaskBasis> _taskEditors = new();
    private CalendarDocument? _taskDocument;
    private TaskBasis? _taskBasis;
    private Task? _taskRead;
    private TaskBasis? _taskReading;
    private long _taskGeneration;
    private bool _taskSaving;
    private (Guid? Operation, string? State, string? Latest, bool Online, bool Editable, string? Day, Guid? LastEdit)? _taskState;
    private event EventHandler? TaskSessionsChanged;
    private bool TaskOnline => !_detached && _session.Connected && Current?.Profile != null;
    private bool TaskReady => TaskOnline && _taskDocument != null && TaskCurrentBasis() == _taskBasis;
    private bool TaskEditable => TaskReady && !_taskSaving && !_session.HasPending &&
        Current is { Maintenance: false, Active: null };
    private bool TaskEditorCurrent(object editor) => TaskReady &&
        _taskEditors.TryGetValue(editor, out var original) && original == _taskBasis;
    private TaskBasis TaskCurrentBasis() => TaskOnline && Current is { Profile: { } p } v
        ? new(v.Position.Epoch, v.Revision, p.Version)
        : throw new InvalidOperationException("后台尚未连接，未提交修改。");
    private static InvalidOperationException TaskConflict() =>
        new("保存冲突，后台、通道或日历修订已变化。请核对草稿并重新读取。");
    private static Reply CheckTaskReply(Reply result)
    {
        if (result.Error is not { } fault) return result;
        if (fault.MayHaveApplied) throw new InvalidOperationException("操作结果待核实，请查询原操作，不要重复提交。");
        if (fault.Code is "revision" or "conflict" or "resync") throw TaskConflict();
        throw new InvalidOperationException(fault.Message + " " + fault.Action);
    }

    partial void RefreshTasks()
    {
        var v = Current;
        var previous = _taskState;
        _taskState = (v?.Active?.Operation, v?.Active?.State, v?.Latest?.Batch, TaskOnline, TaskEditable, v?.TodayKey, v?.LastEdit);
        if (!TaskOnline)
        {
            ++_taskGeneration;
            _taskReading = null;
            _taskBasis = null;
            _taskPreview = null;
            _taskPackagePreview = null;
            if (previous != _taskState) TaskPublish();
            return;
        }
        var basis = TaskCurrentBasis();
        if (_taskSaving) return;
        if (_taskBasis != basis && previous != _taskState) TaskPublish();
        if (_taskBasis != basis || previous != _taskState && (previous?.Operation != v?.Active?.Operation ||
            previous?.State != v?.Active?.State || previous?.Latest != v?.Latest?.Batch || previous?.Online != true))
            _ = TaskObserveAsync(basis);
        else if (previous != _taskState) TaskPublish();
    }

    private void TaskPublish()
    {
        if (_detached) return;
        Notify(nameof(ITaskPage.CanEdit));
        Notify(nameof(ITaskPage.IsRunning));
        Notify(nameof(ITaskPage.ScriptPreferMirrorChyan));
        TaskSessionsChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task TaskObserveAsync(TaskBasis basis)
    {
        try { await TaskEnsureReadAsync(basis); }
        catch (Exception) when (_detached || !TaskOnline || TaskCurrentBasis() != basis)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.tasks.observe-retired.1c00e92e", handledRoute: true);
        }
        catch (Exception)
        {
            FailureLog.Write("tasks.observe", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            Report("任务与日历读取未完成，请重新读取。原草稿已保留。");
        }
    }

    private Task TaskEnsureReadAsync(TaskBasis basis)
    {
        if (_taskReading == basis && _taskRead is { IsCompleted: false }) return _taskRead;
        _taskReading = basis;
        return _taskRead = TaskReadAsync(basis, ++_taskGeneration);
    }

    private async Task TaskReadAsync(TaskBasis basis, long generation)
    {
        using var stream = new MemoryStream();
        TaskEditorChunk? first = null;
        do
        {
            var offset = checked((int)stream.Length);
            var reply = CheckTaskReply(await _session.QueryAsync(new("task-editor", Revision: basis.Revision,
                Offset: offset, Version: basis.Version)));
            var part = reply.TaskEditor ?? throw new InvalidDataException("缺少日历详情。");
            first ??= part;
            if (generation != _taskGeneration || basis != TaskCurrentBasis() || reply.Position.Epoch != basis.Epoch ||
                reply.Revision != basis.Revision || part.Version != basis.Version || part.Offset != offset ||
                part.Total is <= 0 or > TaskEditorWire.Limit || part.Total != first.Total || part.Digest != first.Digest ||
                part.Bytes?.Length != Math.Min(TaskEditorWire.ChunkSize, part.Total - offset) ||
                reply.More != (offset + part.Bytes.Length < part.Total)) throw TaskConflict();
            stream.Write(part.Bytes);
        } while (stream.Length < first.Total);
        var bytes = stream.ToArray();
        var doc = await Task.Run(() =>
        {
            if (TaskEditorWire.Digest(bytes) != first.Digest) throw TaskConflict();
            var document = TaskEditorWire.Unpack<CalendarDocument>(bytes);
            document.Normalize();
            return document;
        });
        if (generation != _taskGeneration || basis != TaskCurrentBasis() || doc.Revision != basis.Revision ||
            doc.CalendarMode != Current!.Automatic) throw TaskConflict();
        _taskDocument = doc;
        _taskBasis = basis;
        if (!_taskSaving) TaskPublish();
    }

    private CalendarDocument TaskSnapshot()
    {
        if (_taskDocument == null || !TaskOnline || _taskBasis != TaskCurrentBasis())
            throw new InvalidOperationException("正在读取后台任务与日历。请稍后重新读取。");
        return _taskDocument.Copy();
    }

    private T TaskRegister<T>(T editor) where T : class
    {
        _taskEditors.Add(editor, TaskCurrentBasis());
        return editor;
    }

    private TaskBasis TaskCheck(long revision, object? editor = null)
    {
        var basis = TaskCurrentBasis();
        if (basis != _taskBasis || revision != basis.Revision || editor != null &&
            (!_taskEditors.TryGetValue(editor, out var original) || original != basis)) throw TaskConflict();
        if (!TaskEditable) throw new InvalidOperationException("当前不可保存，请等待执行或未决操作结束。");
        return basis;
    }

    private async Task<Reply> TaskWriteAsync(TaskBasis basis, Command command, Action<Reply>? accept = null)
    {
        if (TaskCheck(basis.Revision) != basis) throw TaskConflict();
        _taskSaving = true;
        _session.SetDraft("tasks.write", true);
        try
        {
            TaskPublish();
            var reply = CheckTaskReply(await _session.SendForEpochAsync(command, basis.Epoch));
            var current = TaskCurrentBasis();
            if (current.Epoch != basis.Epoch || reply.Position.Epoch != basis.Epoch || reply.Revision != current.Revision ||
                command.Method != "profile" && current.Version != basis.Version) throw TaskConflict();
            await TaskEnsureReadAsync(current);
            if (!TaskReady || current != _taskBasis) throw TaskConflict();
            accept?.Invoke(reply);
            return reply;
        }
        finally
        {
            _taskSaving = false;
            _session.SetDraft("tasks.write", false);
            RefreshTasks();
            TaskPublish();
        }
    }

    private Task<Reply> TaskEditAsync(TaskBasis basis, TaskEditorChange change, string? target = null, Action<Reply>? accept = null) =>
        TaskWriteAsync(basis, new("task-edit", Guid.NewGuid(), basis.Revision, target, Enabled: true,
            Version: basis.Version, TaskEdit: change), accept);

    event EventHandler? ICalendarPage.SessionsChanged { add => TaskSessionsChanged += value; remove => TaskSessionsChanged -= value; }
    bool ICalendarPage.CanEdit => TaskEditable;
    bool ICalendarPage.IsRunning => Current?.Active != null;
    bool ICalendarPage.CalendarReady => TaskReady;
    bool ICalendarPage.IsCurrentEditor(object editor) => TaskEditorCurrent(editor);
    Guid? ICalendarPage.SavedUndoTarget(CalendarEditor editor) =>
        TaskEditable && TaskEditorCurrent(editor) && !editor.IsDirty ? Current?.LastEdit : null;
    void ICalendarPage.TrackTaskDraft(string owner, bool dirty) => _session.SetDraft("tasks." + owner, dirty);
    async Task ICalendarPage.ReloadCalendarAsync()
    {
        await _session.RefreshAsync();
        await TaskEnsureReadAsync(TaskCurrentBasis());
    }
    CalendarDocument ICalendarPage.ReadCalendar() => TaskSnapshot();
    CalendarEditor ICalendarPage.CreateCalendarEditor() => TaskRegister(new CalendarEditor(TaskSnapshot));
    TaskLibrarySession ICalendarPage.CreateTaskLibrary() => TaskRegister(TaskLibrarySession.FromSnapshot(TaskSnapshot));
    void ICalendarPage.Navigate(string target) => Navigate(target);

    Task ICalendarPage.SaveTaskAsync(TaskLibrarySession library)
    {
        var basis = TaskCheck(library.Document.Revision, library);
        var editing = library.Draft ?? throw new InvalidOperationException("请先选择任务。");
        var submitted = editing.Clone();
        var assets = GuiProfileArtifactStore.SubmissionAssets(submitted);
        if (assets.Length != 0)
        {
            var payload = GuiProfileArtifactStore.PackSubmission(submitted, assets);
            return TaskEditAsync(basis, new("save-replay-assets", payload), library.SelectedId, reply =>
            {
                if (reply.Revision != basis.Revision + 1 || string.IsNullOrWhiteSpace(reply.ObjectId)) throw TaskConflict();
                library.AcceptSaved(editing, submitted, reply.ObjectId, reply.Revision.Value);
                _taskEditors.AddOrUpdate(library, TaskCurrentBasis());
                foreach (var asset in assets) GuiProfileArtifactStore.Accept(asset);
            });
        }
        var data = TaskEditorWire.Pack(submitted);
        return TaskEditAsync(basis, new("save", data), library.SelectedId, reply =>
        {
            if (reply.Revision != basis.Revision + 1 || string.IsNullOrWhiteSpace(reply.ObjectId)) throw TaskConflict();
            library.AcceptSaved(editing, submitted, reply.ObjectId, reply.Revision.Value);
            _taskEditors.AddOrUpdate(library, TaskCurrentBasis());
        });
    }
    Task ICalendarPage.ArchiveTaskAsync(TaskLibrarySession library, string id, bool archived) =>
        TaskEditAsync(TaskCheck(library.Document.Revision, library), new(archived ? "archive" : "unarchive"), id);
    Task ICalendarPage.DeleteTaskAsync(TaskLibrarySession library, string id) =>
        TaskEditAsync(TaskCheck(library.Document.Revision, library), new("delete"), id);
    Task ICalendarPage.ReplaceReferencesAsync(TaskLibrarySession library, string id, string replacement) =>
        TaskEditAsync(TaskCheck(library.Document.Revision, library), new("replace", Replacement: replacement), id);

    Task ICalendarPage.SaveCalendarAsync(CalendarEditor editor)
    {
        var doc = editor.Document;
        var basis = TaskCheck(doc.Revision, editor);
        var rules = new CalendarDocument { Revision = doc.Revision, Daily = doc.Daily, Week = doc.Week,
            Days = doc.Days, Bindings = doc.Bindings }.Copy();
        return TaskEditAsync(basis, new("rules", TaskEditorWire.Pack(rules)), accept: r => TaskAdopt(editor, basis, r, rules));
    }
    private void TaskAdopt(CalendarEditor editor, TaskBasis before, Reply reply, CalendarDocument? rules = null)
    {
        if (reply.Revision != before.Revision + 1) throw TaskConflict();
        if (rules != null) editor.AcceptSaved(rules, reply.Revision.Value);
        else if (editor.IsDirty) throw TaskConflict();
        else editor.Reload();
        _taskEditors.AddOrUpdate(editor, TaskCurrentBasis());
    }
    Task ICalendarPage.SetCalendarModeAsync(CalendarEditor editor, bool active)
    {
        if (editor.IsDirty) throw new InvalidOperationException("请先保存排期草稿。");
        var basis = TaskCheck(editor.Document.Revision, editor);
        return TaskWriteAsync(basis, new("automatic", Guid.NewGuid(), basis.Revision, Enabled: active, Version: basis.Version),
            r => TaskAdopt(editor, basis, r));
    }
    Task ICalendarPage.UndoSavedAsync(CalendarEditor editor, Guid operation)
    {
        var basis = TaskCheck(editor.Document.Revision, editor);
        if (editor.IsDirty || Current?.LastEdit != operation) throw TaskConflict();
        return TaskWriteAsync(basis, new("undo", Guid.NewGuid(), basis.Revision, operation.ToString("N"), Version: basis.Version));
    }
    Task ICalendarPage.ImportHistoricalQueueAsync(CalendarEditor editor, string path, QueueIdentityDecisions decisions) =>
        TaskEditAsync(TaskCheck(decisions.Revision, editor), new("import", TaskEditorWire.Pack(decisions), path));
    Task ICalendarPage.BackupCalendarAsync(CalendarEditor editor) =>
        TaskEditAsync(TaskCheck(editor.Document.Revision, editor), new("backup"));
    Task ICalendarPage.RestoreCalendarAsync(CalendarEditor editor, string path) =>
        TaskEditAsync(TaskCheck(editor.Document.Revision, editor), new("restore", Source: path));
}
