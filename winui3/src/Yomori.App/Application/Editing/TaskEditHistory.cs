using System;
using System.Collections.Generic;
using System.Linq;
using Yomori.Models;

namespace Yomori.UseCases.Editing;

internal sealed class TaskEditHistory
{
    private const int MaxUndoSteps = 20;
    private readonly List<(string Operation, int Revision, Func<string, bool> Undo)> _entries = new(MaxUndoSteps);
    public int Count => _entries.Count;
    public void Clear() => _entries.Clear();

    public void Record(string operation, int revision, Func<string, bool> undo)
    {
        if (Count != 0 && _entries[^1].Revision != revision) Clear();
        if (Count == MaxUndoSteps) _entries.RemoveAt(0);
        _entries.Add((operation, revision, undo));
    }

    public static bool SameSubtask(SubtaskConfig left, SubtaskConfig right) =>
        left.Id == right.Id && left.Name == right.Name && left.Enabled == right.Enabled
        && left.Kind == right.Kind && left.DelaySeconds == right.DelaySeconds
        && left.Locator == right.Locator && left.ProfilePath == right.ProfilePath
        && left.ScriptPath == right.ScriptPath && left.Args == right.Args;

    // 保存会用草稿副本替换行。还原原实例使更早的移动继续有效，拒绝覆盖后续独立修改。
    public void RecordSubtaskEdit(string operation, int revision, TaskConfig parent, List<SubtaskConfig> previous,
        Func<List<SubtaskConfig>, string, bool> restore)
    {
        var expected = parent.Subtasks.ToArray();
        var values = expected.Select(item => item.Clone()).ToArray();
        Record(operation, revision, id => parent.Subtasks.SequenceEqual(expected)
            && expected.Zip(values, SameSubtask).All(same => same) && restore(previous, id));
    }

    public bool TryUndo(int revision, string correlation, out string operation)
    {
        operation = "empty";
        if (Count == 0) return false;
        var entry = _entries[^1];
        if (entry.Revision != revision)
        {
            Clear();
            operation = "replaced-task-list";
            return false;
        }
        operation = entry.Operation;
        if (!entry.Undo(correlation)) return false;
        var index = _entries.LastIndexOf(entry);
        if (index >= 0) _entries.RemoveAt(index);
        return true;
    }
}
