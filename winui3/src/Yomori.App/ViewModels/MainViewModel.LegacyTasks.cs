using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Editing;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    internal LegacyTaskPageSession CreateLegacyTaskPageSession() => new(this);

    /// <summary>One page's detached queue and edit drafts. Live objects never cross this boundary.</summary>
    internal sealed class LegacyTaskPageSession
    {
        private readonly MainViewModel _vm;
        private readonly ObservableCollection<TaskConfig> _scope = new();
        private readonly List<TaskConfig> _all = new();
        private readonly Dictionary<TaskConfig, RowState> _byLive = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<TaskConfig, RowState> _byRow = new(ReferenceEqualityComparer.Instance);
        private readonly ConditionalWeakTable<TaskConfig, RowState> _removedRows = new();
        private readonly ConditionalWeakTable<TaskConfig, RowState> _removedLives = new();
        private readonly Dictionary<RowState, TaskConfig> _suspendedDrafts = new();
        private readonly ConditionalWeakTable<MoveSource, TaskMoveSource> _moves = new();
        private readonly ConditionalWeakTable<SubMoveSource, SubtaskMoveSource> _subMoves = new();
        private readonly ConditionalWeakTable<SubtaskEditToken, SubtaskExpected> _subEdits = new();
        private readonly ConditionalWeakTable<DraftIntent, DraftExpected> _draftIntents = new();
        private int _revision = -1;
        private bool _active;
        private int _busy;
        private bool _refreshing;
        private bool _invalidatedDraft;
        internal event Action? DraftChanged;
        internal event Action? ProjectionChanged;
        internal bool IsSynchronizing => _busy != 0 || _refreshing;
        internal bool HasPendingDrafts => _invalidatedDraft || _all.Any(row => _byRow.TryGetValue(row, out var state) &&
            DraftFields.Any(draftField => !draftField.Same(row, state.Baseline)));

        internal LegacyTaskPageSession(MainViewModel vm)
        {
            _vm = vm;
            ScopeTasks = new(_scope);
            Tasks = _all.AsReadOnly();
        }

        internal ReadOnlyObservableCollection<TaskConfig> ScopeTasks { get; }
        internal ReadOnlyCollection<TaskConfig> Tasks { get; }

        internal TaskConfig? SelectedTask
        {
            get => _vm.SelectedTask is { } selected && _byLive.TryGetValue(selected, out var state) &&
                _vm.Tasks.Contains(selected) ? state.Row : null;
            set
            {
                if (!_active) return;
                if (value is null) _vm.SelectedTask = null;
                else if (TryResolve(value, out var state)) _vm.SelectedTask = state.Live;
            }
        }

        internal void Start()
        {
            if (_active) { Refresh(); return; }
            _active = true;
            _refreshing = true;
            try
            {
                // The XAML tree may clear old controls after Stop. Only the draft captured before
                // detaching may survive; never accept writes from inactive bindings.
                foreach (var state in _byRow.Values)
                {
                    var retained = _suspendedDrafts.GetValueOrDefault(state);
                    foreach (var field in DraftFields) field.Copy(retained ?? state.Baseline, state.Row);
                    state.Row.PropertyChanged += OnDraftChanged;
                }
                _suspendedDrafts.Clear();
            }
            finally { _refreshing = false; }
            Refresh();
        }

        internal void Stop()
        {
            if (!_active) return;
            _active = false;
            _suspendedDrafts.Clear();
            foreach (var state in _byRow.Values)
            {
                if (DraftFields.Any(field => !field.Same(state.Row, state.Baseline)))
                    _suspendedDrafts[state] = state.Row.Clone();
                state.Row.PropertyChanged -= OnDraftChanged;
            }
        }

        private sealed class RowState
        {
            internal RowState(TaskConfig live)
            {
                Live = live;
                Row = live.Clone();
                Baseline = live.Clone();
            }

            internal TaskConfig Live { get; }
            internal TaskConfig Row { get; }
            internal TaskConfig Baseline { get; }
            internal Dictionary<SubtaskConfig, SubtaskConfig> LiveToRow { get; } = new(ReferenceEqualityComparer.Instance);
            internal Dictionary<SubtaskConfig, SubtaskConfig> RowToLive { get; } = new(ReferenceEqualityComparer.Instance);
            internal ConditionalWeakTable<SubtaskConfig, SubtaskConfig> RemovedRowToLive { get; } = new();
            internal ConditionalWeakTable<SubtaskConfig, SubtaskConfig> RemovedLiveToRow { get; } = new();
            internal SubtaskConfig[] CurrentLiveSubtasks { get; set; } = [];
            internal SubtaskConfig[] CurrentSubtaskValues { get; set; } = [];
        }

        private interface IDraftField
        {
            string Name { get; }
            bool Same(TaskConfig left, TaskConfig right);
            void Copy(TaskConfig from, TaskConfig to);
        }

        private sealed class DraftField<T> : IDraftField
        {
            private readonly Func<TaskConfig, T> _read;
            private readonly Action<TaskConfig, T> _write;
            private readonly Func<T, T, bool> _same;
            private readonly Func<T, T> _clone;
            internal DraftField(string name, Func<TaskConfig, T> read, Action<TaskConfig, T> write,
                Func<T, T, bool>? same = null, Func<T, T>? clone = null)
            {
                Name = name;
                _read = read;
                _write = write;
                _same = same ?? ((left, right) => EqualityComparer<T>.Default.Equals(left, right));
                _clone = clone ?? (value => value);
            }
            public string Name { get; }
            public bool Same(TaskConfig left, TaskConfig right) => _same(_read(left), _read(right));
            public void Copy(TaskConfig from, TaskConfig to) => _write(to, _clone(_read(from)));
        }

        // Only explicit editable business fields can cross from the detached draft. Never copy
        // task identity, scope/order, enable state, MAS payload, subtasks or display state.
        private static readonly IDraftField[] DraftFields =
        [
            new DraftField<string>(nameof(TaskConfig.Name), t => t.Name, (t, value) => t.Name = value),
            new DraftField<string>(nameof(TaskConfig.ScriptPath), t => t.ScriptPath, (t, value) => t.ScriptPath = value),
            new DraftField<string?>(nameof(TaskConfig.ScriptProjectId), t => t.ScriptProjectId, (t, value) => t.ScriptProjectId = value),
            new DraftField<int>(nameof(TaskConfig.WaitSeconds), t => t.WaitSeconds, (t, value) => t.WaitSeconds = value),
            new DraftField<string>(nameof(TaskConfig.WaitTiming), t => t.WaitTiming, (t, value) => t.WaitTiming = value),
            new DraftField<string>(nameof(TaskConfig.PostTaskAction), t => t.PostTaskAction, (t, value) => t.PostTaskAction = value),
            new DraftField<int>(nameof(TaskConfig.TimeoutMinutes), t => t.TimeoutMinutes, (t, value) => t.TimeoutMinutes = value),
            new DraftField<string>(nameof(TaskConfig.TimeoutAction), t => t.TimeoutAction, (t, value) => t.TimeoutAction = value),
            new DraftField<bool>(nameof(TaskConfig.UseArgs), t => t.UseArgs, (t, value) => t.UseArgs = value),
            new DraftField<string>(nameof(TaskConfig.Args), t => t.Args, (t, value) => t.Args = value),
            new DraftField<string>(nameof(TaskConfig.WaitMode), t => t.WaitMode, (t, value) => t.WaitMode = value),
            new DraftField<string>(nameof(TaskConfig.WaitProcessName), t => t.WaitProcessName, (t, value) => t.WaitProcessName = value),
            new DraftField<string?>(nameof(TaskConfig.WindowProcessKeyword), t => t.WindowProcessKeyword, (t, value) => t.WindowProcessKeyword = value),
            new DraftField<int>(nameof(TaskConfig.ConfirmEnterDelaySeconds), t => t.ConfirmEnterDelaySeconds, (t, value) => t.ConfirmEnterDelaySeconds = value),
            new DraftField<string>(nameof(TaskConfig.ConcurrentGroup), t => t.ConcurrentGroup, (t, value) => t.ConcurrentGroup = value),
            new DraftField<string>(nameof(TaskConfig.ConcurrentPolicy), t => t.ConcurrentPolicy, (t, value) => t.ConcurrentPolicy = value),
            new DraftField<bool>(nameof(TaskConfig.EnableWatchdog), t => t.EnableWatchdog, (t, value) => t.EnableWatchdog = value),
            new DraftField<bool>(nameof(TaskConfig.PreviewStallEnabled), t => t.PreviewStallEnabled, (t, value) => t.PreviewStallEnabled = value),
            new DraftField<bool>(nameof(TaskConfig.PreviewStallForceStop), t => t.PreviewStallForceStop, (t, value) => t.PreviewStallForceStop = value),
            new DraftField<int?>(nameof(TaskConfig.PreviewStallSeconds), t => t.PreviewStallSeconds, (t, value) => t.PreviewStallSeconds = value),
            new DraftField<string>(nameof(TaskConfig.LauncherProcess), t => t.LauncherProcess, (t, value) => t.LauncherProcess = value),
            new DraftField<string>(nameof(TaskConfig.MainProcess), t => t.MainProcess, (t, value) => t.MainProcess = value),
            new DraftField<string>(nameof(TaskConfig.GameProcess), t => t.GameProcess, (t, value) => t.GameProcess = value),
            new DraftField<bool>(nameof(TaskConfig.CloseGameOnScriptExit), t => t.CloseGameOnScriptExit, (t, value) => t.CloseGameOnScriptExit = value),
            new DraftField<string>(nameof(TaskConfig.LaunchPresetId), t => t.LaunchPresetId, (t, value) => t.LaunchPresetId = value),
            new DraftField<int>(nameof(TaskConfig.LaunchPresetRev), t => t.LaunchPresetRev, (t, value) => t.LaunchPresetRev = value),
            new DraftField<bool>(nameof(TaskConfig.ExternalLogEnabled), t => t.ExternalLogEnabled, (t, value) => t.ExternalLogEnabled = value),
            new DraftField<string>(nameof(TaskConfig.ExternalLogPath), t => t.ExternalLogPath, (t, value) => t.ExternalLogPath = value),
            new DraftField<string>(nameof(TaskConfig.ExternalLogPattern), t => t.ExternalLogPattern, (t, value) => t.ExternalLogPattern = value),
            new DraftField<string>(nameof(TaskConfig.ExternalLogEncoding), t => t.ExternalLogEncoding, (t, value) => t.ExternalLogEncoding = value),
            new DraftField<bool>(nameof(TaskConfig.ExternalLogFollowTail), t => t.ExternalLogFollowTail, (t, value) => t.ExternalLogFollowTail = value),
            new DraftField<string>(nameof(TaskConfig.ExternalLogView), t => t.ExternalLogView, (t, value) => t.ExternalLogView = value),
            new DraftField<bool>(nameof(TaskConfig.ExternalLogRecursive), t => t.ExternalLogRecursive, (t, value) => t.ExternalLogRecursive = value),
            new DraftField<string>(nameof(TaskConfig.ExternalLogPresetId), t => t.ExternalLogPresetId, (t, value) => t.ExternalLogPresetId = value),
            new DraftField<int>(nameof(TaskConfig.ExternalLogRev), t => t.ExternalLogRev, (t, value) => t.ExternalLogRev = value),
            new DraftField<bool>(nameof(TaskConfig.ExternalLogTouched), t => t.ExternalLogTouched, (t, value) => t.ExternalLogTouched = value),
            new DraftField<string>(nameof(TaskConfig.CleanupPresetId), t => t.CleanupPresetId, (t, value) => t.CleanupPresetId = value),
            new DraftField<int>(nameof(TaskConfig.CleanupRev), t => t.CleanupRev, (t, value) => t.CleanupRev = value),
            new DraftField<bool>(nameof(TaskConfig.CleanupTouched), t => t.CleanupTouched, (t, value) => t.CleanupTouched = value),
            new DraftField<List<string>>(nameof(TaskConfig.ProcessKeywords), t => t.ProcessKeywords, (t, value) => t.ProcessKeywords = value, (a, b) => a.SequenceEqual(b), items => new List<string>(items)),
            new DraftField<List<string>>(nameof(TaskConfig.WindowKeywords), t => t.WindowKeywords, (t, value) => t.WindowKeywords = value, (a, b) => a.SequenceEqual(b), items => new List<string>(items)),
            new DraftField<List<string>>(nameof(TaskConfig.ExternalLogKeywords), t => t.ExternalLogKeywords, (t, value) => t.ExternalLogKeywords = value, (a, b) => a.SequenceEqual(b), items => new List<string>(items)),
        ];

        private bool TryResolve(TaskConfig row, out RowState state)
        {
            if (_active && _vm._dispatcher.HasThreadAccess && _revision == _vm.TaskListRevision && _byRow.TryGetValue(row, out var found) &&
                _vm.Tasks.Count(item => ReferenceEquals(item, found.Live)) == 1)
            {
                state = found;
                return true;
            }
            state = null!;
            return false;
        }

        private void OnDraftChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (!_active || _refreshing || _busy != 0 || sender is not TaskConfig row || !TryResolve(row, out var state)) return;
            var property = args.PropertyName switch
            {
                nameof(TaskConfig.ProcessKeywordsText) => nameof(TaskConfig.ProcessKeywords),
                nameof(TaskConfig.WindowKeywordsText) => nameof(TaskConfig.WindowKeywords),
                nameof(TaskConfig.ExternalLogKeywordsText) => nameof(TaskConfig.ExternalLogKeywords),
                _ => args.PropertyName,
            };
            if (DraftFields.Any(field => field.Name == property && !field.Same(row, state.Baseline)))
                DraftChanged?.Invoke();
        }

        internal void Refresh()
        {
            if (!_active || _refreshing || _busy != 0) return;
            _refreshing = true;
            try
            {
                if (_revision != _vm.TaskListRevision)
                {
                    _invalidatedDraft |= HasPendingDrafts;
                    foreach (var entry in _byRow.Values) entry.Row.PropertyChanged -= OnDraftChanged;
                    _byLive.Clear();
                    _byRow.Clear();
                    _removedRows.Clear();
                    _removedLives.Clear();
                    _suspendedDrafts.Clear();
                    _revision = _vm.TaskListRevision;
                }
                foreach (var pair in _byLive.Where(pair => !_vm.Tasks.Contains(pair.Key)).ToArray())
                {
                    var state = pair.Value;
                    if (DraftFields.Any(field => !field.Same(state.Row, state.Baseline))) _invalidatedDraft = true;
                    state.Row.PropertyChanged -= OnDraftChanged;
                    _byLive.Remove(pair.Key);
                    _byRow.Remove(state.Row);
                    _removedRows.Add(state.Row, state);
                    _removedLives.Add(state.Live, state);
                }
                _all.Clear();
                foreach (var live in _vm.Tasks.Distinct<TaskConfig>(ReferenceEqualityComparer.Instance))
                {
                    if (!_byLive.TryGetValue(live, out var state))
                    {
                        if (_removedLives.TryGetValue(live, out var prior))
                        {
                            state = prior;
                            _removedLives.Remove(live);
                            _removedRows.Remove(state.Row);
                        }
                        else
                        {
                            state = new(live);
                            for (int i = 0; i < Math.Min(live.Subtasks.Count, state.Row.Subtasks.Count); i++)
                                if (live.Subtasks[i] is { } child) RememberSubtask(state, child, state.Row.Subtasks[i]);
                        }
                        _byLive.Add(live, state);
                        _byRow.Add(state.Row, state);
                        state.Row.PropertyChanged += OnDraftChanged;
                    }
                    SyncRow(state);
                    _all.Add(state.Row);
                }
                var desired = _vm.ScopeTasks.Where(_byLive.ContainsKey).Select(task => _byLive[task].Row)
                    .Distinct<TaskConfig>(ReferenceEqualityComparer.Instance).ToArray();
                // Keep existing ListView containers and animation ownership when rows move.
                for (var i = _scope.Count - 1; i >= 0; i--)
                    if (!desired.Contains(_scope[i])) _scope.RemoveAt(i);
                for (var i = 0; i < desired.Length; i++)
                {
                    if (i < _scope.Count && ReferenceEquals(_scope[i], desired[i])) continue;
                    var at = _scope.IndexOf(desired[i]);
                    if (at >= 0) _scope.Move(at, i);
                    else _scope.Insert(i, desired[i]);
                }
            }
            finally { _refreshing = false; }
        }

        private static void RememberSubtask(RowState state, SubtaskConfig live, SubtaskConfig row)
        {
            state.RemovedLiveToRow.Remove(live);
            state.RemovedRowToLive.Remove(row);
            state.LiveToRow[live] = row;
            state.RowToLive[row] = live;
        }

        private static void SyncSubtask(SubtaskConfig live, SubtaskConfig row)
        {
            row.Id = live.Id;
            row.Name = live.Name;
            row.Enabled = live.Enabled;
            row.Kind = live.Kind;
            row.DelaySeconds = live.DelaySeconds;
            row.Locator = live.Locator;
            row.ProfilePath = live.ProfilePath;
            row.ScriptPath = live.ScriptPath;
            row.Args = live.Args;
        }

        private static void SyncRow(RowState state)
        {
            var live = state.Live;
            var row = state.Row;
            var hadDraft = DraftFields.Any(field => !field.Same(row, state.Baseline));
            if (!hadDraft) { state.Baseline.TaskKind = live.TaskKind; state.Baseline.ChannelId = live.ChannelId; }
            foreach (var field in DraftFields)
            {
                // Do not overwrite a pending draft with an external edit. Commit checks the
                // original displayed baseline against the actual live field before applying.
                if (field.Same(row, state.Baseline) || field.Same(row, live))
                {
                    if (!field.Same(row, live)) { field.Copy(live, row); row.NotifyDetachedKeywordText(field.Name); }
                    field.Copy(live, state.Baseline);
                }
            }

            row.TaskKind = live.TaskKind;
            row.Enabled = live.Enabled;
            row.ChannelId = live.ChannelId;
            row.ChannelDisplay = live.ChannelDisplay;
            row.Order = live.Order;
            row.ScopeOrder = live.ScopeOrder;
            row.McpTaskId = live.McpTaskId;
            row.DailyPlanId = live.DailyPlanId;
            row.MasPlugin = live.MasPlugin;
            row.MasCommunityHash = live.MasCommunityHash;
            row.MasProfileJson = live.MasProfileJson;

            foreach (var pair in state.LiveToRow.Where(pair => !live.Subtasks.Contains(pair.Key)).ToArray())
            {
                state.LiveToRow.Remove(pair.Key);
                if (state.RowToLive.TryGetValue(pair.Value, out var mapped) && ReferenceEquals(mapped, pair.Key))
                    state.RowToLive.Remove(pair.Value);
                state.RemovedLiveToRow.Remove(pair.Key);
                state.RemovedRowToLive.Remove(pair.Value);
                state.RemovedLiveToRow.Add(pair.Key, pair.Value);
                state.RemovedRowToLive.Add(pair.Value, pair.Key);
            }
            var children = new List<SubtaskConfig>();
            foreach (var child in live.Subtasks.Distinct<SubtaskConfig>(ReferenceEqualityComparer.Instance))
            {
                if (child is null) continue;
                if (!state.LiveToRow.TryGetValue(child, out var rowChild))
                {
                    rowChild = state.RemovedLiveToRow.TryGetValue(child, out var retained) ? retained : child.Clone();
                    RememberSubtask(state, child, rowChild);
                    if (!TaskEditHistory.SameSubtask(child, rowChild)) SyncSubtask(child, rowChild);
                }
                else if (!TaskEditHistory.SameSubtask(child, rowChild)) SyncSubtask(child, rowChild);
                children.Add(rowChild);
            }
            if (!row.Subtasks.SequenceEqual(children)) row.Subtasks = children;
            state.CurrentLiveSubtasks = live.Subtasks.Where(child => child is not null).ToArray();
            state.CurrentSubtaskValues = state.CurrentLiveSubtasks.Select(s => s.Clone()).ToArray();
        }

        private bool AllowedEdit() => _active && _vm._dispatcher.HasThreadAccess && !_vm.IsRunning
            && !_vm._applyingConfig && _revision == _vm.TaskListRevision;

        internal bool CommitDrafts(string correlation)
        {
            if (!_active || _busy != 0) return true;
            if (_invalidatedDraft)
            {
                _invalidatedDraft = false;
                FailureLog.Write("task-edit.detached-draft-list-replaced", correlation: correlation, level: FailureLog.Level.Warning);
                return false;
            }
            var dirty = _all.Where(row => _byRow.TryGetValue(row, out var s) &&
                DraftFields.Any(field => !field.Same(row, s.Baseline))).ToArray();
            if (dirty.Length == 0) return true;
            if (!AllowedEdit()) return false;
            var entries = new List<(RowState State, IDraftField[] Fields, TaskConfig Previous, TaskConfig Requested)>();
            foreach (var row in dirty)
            {
                if (!TryResolve(row, out var state) || state.Live.IsLegacyMasTask ||
                    state.Live.TaskKind != state.Baseline.TaskKind || state.Live.ChannelId != state.Baseline.ChannelId)
                {
                    if (_byRow.TryGetValue(row, out var stale)) RejectDraft(stale, correlation);
                    return false;
                }
                var fields = DraftFields.Where(field => !field.Same(row, state.Baseline) &&
                    !field.Same(row, state.Live)).ToArray();
                if (fields.Any(field => !field.Same(state.Live, state.Baseline)))
                {
                    // Return the actual persisted values instead of letting an invisible revision
                    // conflict trap the editor forever. The user can review the current values and retry.
                    RejectDraft(state, correlation);
                    return false;
                }
                if (fields.Length > 0) entries.Add((state, fields, state.Live.Clone(), state.Row.Clone()));
            }
            if (entries.Count == 0) { Refresh(); return true; }
            _busy++;
            try
            {
                return _vm.TrySaveEdit("task-edit.detached-draft", correlation, () =>
                {
                    foreach (var entry in entries)
                        foreach (var field in entry.Fields) field.Copy(entry.Requested, entry.State.Live);
                }, () =>
                {
                    RestoreEach(entries.SelectMany(entry => entry.Fields.Select(field =>
                        (Action)(() => field.Copy(entry.Previous, entry.State.Live)))));
                });
            }
            finally { CompleteChange(); }
        }

        private void RejectDraft(RowState state, string correlation)
        {
            FailureLog.Write("task-edit.draft-stale-field", correlation: correlation, level: FailureLog.Level.Warning);
            _refreshing = true;
            try
            {
                foreach (var field in DraftFields)
                {
                    field.Copy(state.Live, state.Row);
                    state.Row.NotifyDetachedKeywordText(field.Name);
                    field.Copy(state.Live, state.Baseline);
                }
                state.Baseline.TaskKind = state.Live.TaskKind;
                state.Baseline.ChannelId = state.Live.ChannelId;
            }
            finally { _refreshing = false; }
            ProjectionChanged?.Invoke();
        }

        private void CompleteChange()
        {
            _busy--;
            Refresh();
            if (_busy == 0) ProjectionChanged?.Invoke();
        }

        private bool SaveListEdit(string operation, string correlation, Action apply)
        {
            if (!AllowedEdit()) return false;
            var previous = _vm.Tasks.Select(t => (Task: t, t.Order, t.ScopeOrder, t.ChannelId, t.ChannelDisplay)).ToArray();
            var scopeId = _vm.SelectedScope?.Id;
            var selected = _vm.SelectedTask;
            _busy++;
            try
            {
                return _vm.TrySaveEdit(operation, correlation, apply, () =>
                {
                    var restore = new List<Action> { () => _vm.Tasks.Clear() };
                    foreach (var item in previous)
                    {
                        restore.Add(() => item.Task.Order = item.Order);
                        restore.Add(() => item.Task.ScopeOrder = item.ScopeOrder);
                        restore.Add(() => item.Task.ChannelId = item.ChannelId);
                        restore.Add(() => item.Task.ChannelDisplay = item.ChannelDisplay);
                        restore.Add(() => _vm.Tasks.Add(item.Task));
                    }
                    restore.Add(_vm.RefreshChannelScopes);
                    restore.Add(() => _vm.SelectedScope = _vm.ChannelScopes.FirstOrDefault(s => s.Id == scopeId));
                    restore.Add(() => _vm.SelectedTask = selected);
                    RestoreEach(restore);
                });
            }
            finally { CompleteChange(); }
        }

        private static void RestoreEach(IEnumerable<Action> operations)
        {
            Exception? failure = null;
            foreach (var restore in operations)
            {
                // ObservableObject mutates before notifications, so still attempt every remaining
                // field/collection/selection restore when a notification throws.
                var error = TaskEditRollback.RestoreItem(restore);
                failure ??= error;
            }
            if (failure is not null) throw new InvalidOperationException("恢复旧任务编辑时通知失败。", failure);
        }

        internal TaskConfig? AddTaskRelativeToSelection(string kind, LaunchProject? project = null, bool append = false)
        {
            TaskConfig? added = null;
            if (!SaveListEdit("task-edit.add", NewId(), () =>
            {
                added = _vm.AddTaskRelativeToSelection(kind, project, append);
                if (added is null) throw new InvalidOperationException("当前通道不允许添加任务。");
            })) return null;
            return added is not null && _byLive.TryGetValue(added, out var state) ? state.Row : null;
        }

        internal bool RemoveTaskForUndo(TaskConfig row, string correlation)
        {
            if (!TryResolve(row, out var state) || state.Live.IsFinishTask) return false;
            return SaveListEdit("task-edit.undo-add", correlation, () => _vm.RemoveTaskForUndo(state.Live));
        }

        internal bool DeleteTask(TaskConfig row, string correlation)
        {
            if (!TryResolve(row, out var state) || state.Live.IsFinishTask ||
                !ReferenceEquals(_vm.SelectedTask, state.Live)) return false;
            return SaveListEdit("task-edit.delete", correlation, _vm.DeleteSelectedTask);
        }

        internal bool RestoreTaskPosition(TaskConfig row, int absoluteIndex, string scopeId, int index, string correlation)
        {
            if (!AllowedEdit() || !_removedRows.TryGetValue(row, out var state) || _vm.Tasks.Contains(state.Live)) return false;
            var scope = _vm.ChannelScopes.FirstOrDefault(item => string.Equals(item.Id, scopeId, StringComparison.OrdinalIgnoreCase));
            if (scope is null) return false;
            return SaveListEdit("task-edit.undo-delete", correlation, () =>
            {
                _vm.RestoreTask(state.Live, absoluteIndex);
                state.Live.ChannelId = scopeId;
                var ordered = TaskScopePlanner.TasksForScope(_vm.Tasks, scopeId);
                ordered.Remove(state.Live);
                ordered.Insert(Math.Clamp(index, 0, ordered.Count), state.Live);
                TaskScopePlanner.ApplyScopeSequence(ordered);
                TaskScopePlanner.RenumberScope(ordered);
                _vm.SelectedScope = _vm.ChannelScopes.FirstOrDefault(s => string.Equals(s.Id, scopeId, StringComparison.OrdinalIgnoreCase));
                _vm.RefreshScopeTasks();
                _vm.SelectedTask = state.Live;
            });
        }

        internal SubtaskConfig? AddSubtaskToSelectedParent()
        {
            if (!AllowedEdit() || _vm.SelectedTask is null) return null;
            var parent = _vm.SelectedTask;
            _busy++;
            SubtaskConfig? added;
            try { added = _vm.AddSubtaskToSelectedParent(); }
            finally { CompleteChange(); }
            return added is not null && _byLive.TryGetValue(parent, out var state) &&
                state.LiveToRow.TryGetValue(added, out var row) ? row : null;
        }

        internal sealed class DraftIntent { }
        private sealed record DraftExpected(RowState State, int Revision, TaskConfig Displayed);

        internal DraftIntent CaptureDraftIntent(TaskConfig row)
        {
            var token = new DraftIntent();
            if (TryResolve(row, out var state)) _draftIntents.Add(token, new(state, _revision, row.Clone()));
            return token;
        }

        internal bool IsDraftIntentCurrent(TaskConfig row, DraftIntent token) =>
            TryResolve(row, out var state) && _draftIntents.TryGetValue(token, out var expected) &&
            expected.Revision == _revision && ReferenceEquals(expected.State, state) &&
            expected.Displayed.ChannelId == state.Live.ChannelId && expected.Displayed.TaskKind == state.Live.TaskKind &&
            DraftFields.All(field => field.Same(row, expected.Displayed) && field.Same(state.Live, expected.Displayed));

        internal sealed class SubtaskEditToken { }
        private sealed record SubtaskExpected(RowState State, int Revision, string ChannelId, string TaskKind, SubtaskConfig[] Items, SubtaskConfig[] Values);

        internal SubtaskEditToken CaptureSubtaskEdit(TaskConfig row)
        {
            var token = new SubtaskEditToken();
            if (TryResolve(row, out var state) && state.CurrentLiveSubtasks.Length == state.Live.Subtasks.Count &&
                state.CurrentLiveSubtasks.Distinct<SubtaskConfig>(ReferenceEqualityComparer.Instance).Count() == state.CurrentLiveSubtasks.Length)
                _subEdits.Add(token, new(state, _revision, row.ChannelId, row.TaskKind, state.CurrentLiveSubtasks.ToArray(),
                    state.CurrentSubtaskValues.Select(item => item.Clone()).ToArray()));
            return token;
        }

        internal bool? IsProfileReferenced(TaskConfig row, string profile)
        {
            if (!TryResolve(row, out _)) return null;
            // A failed write or replaced projection cannot prove the durable file unreferenced.
            // Never use a detached row's child list as authority for deletion.
            try
            {
                if (_vm.Tasks.Any(task => task.Subtasks.Any(step =>
                    string.Equals(step.ProfilePath, profile, StringComparison.OrdinalIgnoreCase)))) return true;
                if (_vm.Config.Tasks.Any(task => task.Subtasks.Any(step =>
                    string.Equals(step.ProfilePath, profile, StringComparison.OrdinalIgnoreCase)))) return true;
                var path = Path.Combine(AppPaths.BaseDir, AppPaths.ConfigFileName);
                // Read the actual durable document strictly. Load() may silently recover defaults;
                // a missing, unreadable or unrecognized file cannot authorize asset cleanup.
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                if (!document.RootElement.TryGetProperty("tasks", out var tasks) || tasks.ValueKind != JsonValueKind.Array)
                    return null;
                foreach (var task in tasks.EnumerateArray())
                {
                    if (task.ValueKind != JsonValueKind.Object) return null;
                    if (!task.TryGetProperty("subtasks", out var steps)) continue;
                    if (steps.ValueKind != JsonValueKind.Array) return null;
                    foreach (var step in steps.EnumerateArray())
                    {
                        if (step.ValueKind != JsonValueKind.Object) return null;
                        if (!step.TryGetProperty("profile_path", out var value)) continue;
                        if (value.ValueKind == JsonValueKind.Null) continue;
                        if (value.ValueKind != JsonValueKind.String) return null;
                        if (string.Equals(value.GetString(), profile, StringComparison.OrdinalIgnoreCase)) return true;
                    }
                }
                return false;
            }
            catch (Exception error)
            {
                FailureLog.Write("task-edit.profile-reference-unconfirmed", error, level: FailureLog.Level.Warning);
                return null;
            }
        }

        internal bool TrySaveSubtasks(TaskConfig row, List<SubtaskConfig> subtasks, string? correlation, SubtaskEditToken expected)
        {
            correlation ??= NewId();
            if (!AllowedEdit() || !TryResolve(row, out var state) ||
                subtasks.Any(item => item is null) ||
                subtasks.Distinct<SubtaskConfig>(ReferenceEqualityComparer.Instance).Count() != subtasks.Count ||
                !_subEdits.TryGetValue(expected, out var baseline) || !ReferenceEquals(baseline.State, state) ||
                baseline.Revision != _revision || baseline.ChannelId != state.Live.ChannelId ||
                baseline.TaskKind != state.Live.TaskKind || !state.Live.Subtasks.SequenceEqual(baseline.Items) ||
                !state.Live.Subtasks.Zip(baseline.Values, TaskEditHistory.SameSubtask).All(equal => equal))
            {
                FailureLog.Write("task-edit.detached-subtasks-stale", correlation: correlation, level: FailureLog.Level.Warning);
                Refresh();
                return false;
            }
            var actual = subtasks.Select(item =>
                (state.RowToLive.TryGetValue(item, out var live) || state.RemovedRowToLive.TryGetValue(item, out live)) && TaskEditHistory.SameSubtask(live, item)
                    ? live : item.Clone()).ToList();
            _busy++;
            try
            {
                if (!_vm.TrySaveSubtasks(state.Live, actual, correlation)) return false;
                for (var i = 0; i < actual.Count; i++) RememberSubtask(state, actual[i], subtasks[i]);
                return true;
            }
            finally { CompleteChange(); }
        }

        internal bool TrySaveTaskToggles(IReadOnlyList<(TaskConfig Task, bool Enabled, bool Previous)> changes,
            string correlation) => TrySaveTaskToggles(changes, correlation, out _);

        internal bool TrySaveTaskToggles(IReadOnlyList<(TaskConfig Task, bool Enabled, bool Previous)> changes,
            string correlation, out TaskConfig[] appliedRows)
        {
            appliedRows = [];
            if (changes.Count == 0) return true;
            if (!AllowedEdit()) return false;
            var actual = new List<(TaskConfig Task, bool Enabled, bool Previous)>();
            var applied = new List<TaskConfig>();
            var unique = new HashSet<TaskConfig>(ReferenceEqualityComparer.Instance);
            foreach (var item in changes)
            {
                if (!TryResolve(item.Task, out var state) || !unique.Add(state.Live)) return false;
                var previous = state.Live.Enabled;
                // An external edit already requesting the same state is a no-op, not an undoable
                // write. Otherwise the user's displayed baseline must still match actual state.
                if (previous == item.Enabled) continue;
                if (previous != item.Previous) { Refresh(); return false; }
                actual.Add((state.Live, item.Enabled, previous));
                applied.Add(item.Task);
            }
            _busy++;
            try
            {
                if (!_vm.TrySaveTaskToggles(actual, correlation)) return false;
                appliedRows = applied.ToArray();
                return true;
            }
            finally { CompleteChange(); }
        }

        internal sealed record MoveSource(TaskConfig Task, string ScopeId, int Revision, TaskConfig[] Rows)
        {
            public int Index => Array.IndexOf(Rows, Task);
        }

        internal sealed record SubMoveSource(MoveSource Parent, SubtaskConfig Item, SubtaskConfig[] Siblings)
        {
            public int Index => Array.IndexOf(Siblings, Item);
        }

        internal MoveSource Capture(TaskConfig row)
        {
            if (!TryResolve(row, out var state)) return new(row, row.ChannelId, -1, []);
            var actual = _vm.TaskMover.Capture(state.Live);
            var projection = new MoveSource(row, actual.ScopeId, actual.Revision,
                actual.Rows.Where(_byLive.ContainsKey).Select(t => _byLive[t].Row).ToArray());
            _moves.Add(projection, actual);
            return projection;
        }

        internal SubMoveSource Capture(TaskConfig parent, SubtaskConfig item)
        {
            var projection = new SubMoveSource(Capture(parent), item, parent.Subtasks.ToArray());
            if (TryResolve(parent, out var state) && state.RowToLive.TryGetValue(item, out var live))
                _subMoves.Add(projection, _vm.TaskMover.Capture(state.Live, live));
            return projection;
        }

        internal bool IsCurrent(MoveSource source) =>
            AllowedEdit() && _moves.TryGetValue(source, out var actual) && _vm.TaskMover.IsCurrent(actual)
            && source.Rows.SequenceEqual(ScopeTasks);

        internal bool MatchesVisibleQueue(MoveSource source) =>
            _moves.TryGetValue(source, out var actual) && _vm.MatchesVisibleQueue(actual);

        internal bool IsCurrent(SubMoveSource source) =>
            AllowedEdit() && _subMoves.TryGetValue(source, out var actual) && _vm.TaskMover.IsCurrent(actual)
            && source.Siblings.SequenceEqual(source.Parent.Task.Subtasks);

        private TaskMoveResult RunMove(Func<TaskMoveResult> apply)
        {
            _busy++;
            TaskMoveResult result;
            try { result = apply(); }
            finally { CompleteChange(); }
            if (result.Undo is not { } undo) return result;
            return new(result.Succeeded, correlation =>
            {
                if (!AllowedEdit()) return false;
                _busy++;
                try { return undo(correlation); }
                finally { CompleteChange(); }
            });
        }

        internal TaskMoveResult ByOffset(MoveSource source, int delta, string correlation) =>
            IsCurrent(source) && _moves.TryGetValue(source, out var actual)
                ? RunMove(() => _vm.TaskMover.ByOffset(actual, delta, correlation)) : new(false);

        internal TaskMoveResult ToIndex(MoveSource source, int target, string correlation) =>
            IsCurrent(source) && _moves.TryGetValue(source, out var actual)
                ? RunMove(() => _vm.TaskMover.ToIndex(actual, target, correlation)) : new(false);

        internal TaskMoveResult AcrossScopes(MoveSource source, string target, string correlation) =>
            IsCurrent(source) && _moves.TryGetValue(source, out var actual)
                ? RunMove(() => _vm.TaskMover.AcrossScopes(actual, target, correlation)) : new(false);

        internal TaskMoveResult ReorderSubtask(SubMoveSource source, int target, string correlation) =>
            IsCurrent(source) && _subMoves.TryGetValue(source, out var actual)
                ? RunMove(() => _vm.TaskMover.ReorderSubtask(actual, target, correlation)) : new(false);

        private static string NewId() => Guid.NewGuid().ToString("N")[..12];
    }
}
