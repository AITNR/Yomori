using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    private IScriptEditObserver? ScriptEditor { get; set; }
    private List<Func<bool>> PendingScriptUndo { get; } = new();

    private sealed class EditorLease(MainViewModel host, IScriptEditObserver editor) : IDisposable
    {
        public void Dispose()
        {
            if (!ReferenceEquals(host._editorLease, this)) return;
            host._editorLease = null;
            if (ReferenceEquals(host.ScriptEditor, editor)) host.ScriptEditor = null;
        }
    }

    private EditorLease? _editorLease;
    IDisposable ITaskPage.AttachEditor(IScriptEditObserver editor, Action<Func<bool>> recordUndo)
    {
        var lease = new EditorLease(this, editor);
        _editorLease = lease;
        ScriptEditor = editor;
        try
        {
            foreach (var undo in PendingScriptUndo) recordUndo(undo);
            PendingScriptUndo.Clear();
            return lease;
        }
        catch (Exception error)
        {
            lease.Dispose();
            FailureLog.Write("task-edit.attach-editor", error);
            throw;
        }
    }
    internal string? ScriptEditBlocker => !CanEdit ? "queue_running" : _pendingScriptStarts > 0 ? "start_pending"
        : _applyingConfig ? "config_applying" : ScriptEditor?.ScriptEditBlocker;
    internal bool CanEditScripts => ScriptEditBlocker is null;

    internal bool SaveScriptEdit(TaskConfig? current, TaskConfig draft, string diagnosticId)
    {
        if (current is null) draft.McpTaskId = Guid.NewGuid().ToString("N");
        if (!CanEditScripts || !ScriptSetup.SaveEdit(Tasks, Config.Rdp.Channels, current, draft, () => SaveConfig(diagnosticId), out var undo))
        {
            FailureLog.Write("mcp-script.save-edit-rejected", correlation: diagnosticId, level: FailureLog.Level.Warning);
            Config.Tasks = new(Tasks);
            return false;
        }
        bool Undo()
        {
            if (!CanEditScripts || ScriptTransferGate.Busy) return false;
            var ok = undo();
            if (!ok) Config.Tasks = new(Tasks);
            RefreshChannelScopes();
            ScriptEditor?.ScriptEditSaved(null);
            return ok;
        }
        RefreshChannelScopes();
        if (ScriptEditor is { } editor) editor.ScriptEditSaved(Undo);
        else
        {
            if (PendingScriptUndo.Count >= 20) PendingScriptUndo.RemoveAt(0);
            PendingScriptUndo.Add(Undo);
        }
        return true;
    }
}
