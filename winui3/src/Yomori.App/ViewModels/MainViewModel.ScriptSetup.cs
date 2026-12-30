using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    internal string? ScriptEditBlocker => !CanEdit ? "run_active" : _pendingScriptStarts > 0 ? "start_pending"
        : _applyingConfig ? "config_applying" : App.MainWindow?.CalendarRequestClean == false ? "editor_dirty" : null;
    internal bool CanEditScripts => ScriptEditBlocker is null;
}
