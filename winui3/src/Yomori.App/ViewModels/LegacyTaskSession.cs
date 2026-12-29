using System.Collections.ObjectModel;
using Yomori.Models;
using Yomori.UseCases.Editing;

namespace Yomori.ViewModels;

internal interface ILegacyTaskSession : ILegacyTaskToggleEditor
{
    event Action? DraftChanged;
    event Action? ProjectionChanged;
    bool IsSynchronizing { get; }
    bool HasPendingDrafts { get; }
    ReadOnlyObservableCollection<TaskConfig> ScopeTasks { get; }
    ReadOnlyCollection<TaskConfig> Tasks { get; }
    TaskConfig? SelectedTask { get; set; }
    void Start();
    void Stop();
    void Refresh();
    bool CommitDrafts(string correlation);
    TaskConfig? AddTaskRelativeToSelection(string kind, LaunchProject? project = null, bool append = false);
    bool RemoveTaskForUndo(TaskConfig row, string correlation);
    bool DeleteTask(TaskConfig row, string correlation);
    bool RestoreTaskPosition(TaskConfig row, int absoluteIndex, string scopeId, int index, string correlation);
    SubtaskConfig? AddSubtaskToSelectedParent();
    DraftIntent CaptureDraftIntent(TaskConfig row);
    bool IsDraftIntentCurrent(TaskConfig row, DraftIntent token);
    SubtaskEditToken CaptureSubtaskEdit(TaskConfig row);
    bool? IsProfileReferenced(TaskConfig row, string profile);
    bool TrySaveSubtasks(TaskConfig row, List<SubtaskConfig> subtasks, string? correlation, SubtaskEditToken expected);
    MoveSource Capture(TaskConfig row);
    SubMoveSource Capture(TaskConfig parent, SubtaskConfig item);
    bool IsCurrent(MoveSource source);
    bool MatchesVisibleQueue(MoveSource source);
    bool IsCurrent(SubMoveSource source);
    TaskMoveResult ByOffset(MoveSource source, int delta, string correlation);
    TaskMoveResult ToIndex(MoveSource source, int target, string correlation);
    TaskMoveResult AcrossScopes(MoveSource source, string target, string correlation);
    TaskMoveResult ReorderSubtask(SubMoveSource source, int target, string correlation);
}
