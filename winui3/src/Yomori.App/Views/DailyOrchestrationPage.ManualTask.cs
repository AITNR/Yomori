using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Views;

public sealed partial class DailyOrchestrationPage
{
    // The task definition is shared. Keep the destination on this dialog, never on TaskConfig.
    private sealed record ManualTarget(long Generation, CalendarEditor Editor, long Revision,
        DateOnly Day, string Rule, string Source, string? SlotId, string? Time,
        string Channel, string TargetKey, bool HasQueue);

    private static Grid ManualSearchRow(TextBox search, Action chooseManual)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var button = new Button { Content = "手动添加", CornerRadius = new CornerRadius(9) };
        AutomationProperties.SetAutomationId(button, "BoardManualAdd");
        button.Click += (_, _) => chooseManual();
        Grid.SetColumn(button, 1);
        row.Children.Add(search);
        row.Children.Add(button);
        return row;
    }

    private ManualTarget? CaptureManualTarget(string id)
    {
        if (_editor is null || !Editable || Dirty) return null;
        var slots = CurrentSlots();
        var slot = slots.ElementAtOrDefault(_slotIndex);
        if (slots.Count != 0 && (slot is null || string.IsNullOrWhiteSpace(slot.Id))) return null;
        return new(_loadGeneration, _editor, _document.Revision, _day, RuleKey, _editor.SourceKey(RuleKey),
            slot?.Id, slot?.Time, id, VM.CalendarTargetKey(id), FindQueue(slot, id) != null);
    }

    private static bool MatchesManualSlot(ManualTarget target, IReadOnlyList<CalendarSlot> slots, int index)
    {
        if (target.SlotId is null) return slots.Count == 0 && !target.HasQueue;
        if (slots.ElementAtOrDefault(index) is not { } slot || slot.Id != target.SlotId || slot.Time != target.Time ||
            slots.Count(item => Ids.Equals(item.Id, target.SlotId)) != 1) return false;
        return slot.Queues.Count(q => Ids.Equals(TaskScopePlanner.NormalizeId(q.ChannelId), target.Channel)) ==
            (target.HasQueue ? 1 : 0);
    }

    private bool ManualTargetCurrent(ManualTarget target)
    {
        // A confirmed library save advances the Host revision. The board must still be the original clean view.
        return IsLoaded && _loadGeneration == target.Generation && ReferenceEquals(_editor, target.Editor) &&
            _ready && !_conflict && !History && !Dirty && VM.CanEdit && _day == target.Day && RuleKey == target.Rule &&
            target.Editor.Document.Revision == target.Revision && target.Editor.SourceKey(target.Rule) == target.Source &&
            MatchesManualSlot(target, CurrentSlots(), _slotIndex) && target.TargetKey.Length != 0 &&
            VM.CalendarTargetKey(target.Channel) == target.TargetKey && (target.Channel.Length == 0 ||
                VM.CaptureCalendarPageChannels().Count(c => Ids.Equals(TaskScopePlanner.NormalizeId(c.Id), target.Channel)) == 1);
    }

    private enum ManualResult { None, Unavailable, LibraryOnly, Added }

    private async Task<ManualResult> AddManualTaskAsync(ManualTarget? target, string channelName)
    {
        if (target is null || !Editable || !ManualTargetCurrent(target)) return ManualResult.Unavailable;

        var library = VM.CreateTaskLibrary();
        library.Create(new TaskConfig { Name = "" });
        var draft = library.Draft!;
        var name = new TextBox { Header = "任务名称" };
        var path = new TextBox { Header = "脚本路径", PlaceholderText = "可稍后在任务设置中填写" };
        AutomationProperties.SetAutomationId(name, "BoardManualTaskName");
        AutomationProperties.SetAutomationId(path, "BoardManualTaskPath");
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap,
            Text = "任务将保存到任务库，添加到此通道后还需保存排期。" };
        var body = new StackPanel { Spacing = 12, Width = Math.Min(408, Math.Max(240, XamlRoot.Size.Width - 120)) };
        body.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap,
            Text = $"{Target}   ·   {target.Time ?? "手动启动"}   ·   {channelName}" });
        body.Children.Add(name);
        body.Children.Add(path);
        body.Children.Add(note);
        var dialog = Dialog("手动添加脚本", body, "保存任务并添加");
        dialog.IsPrimaryButtonEnabled = false;
        dialog.Opened += (_, _) => name.Focus(FocusState.Programmatic);
        var submitted = false;
        var accepted = false;
        name.TextChanged += (_, _) =>
        {
            if (submitted) return;
            draft.Name = name.Text.Trim();
            dialog.IsPrimaryButtonEnabled = draft.Name.Length != 0;
        };
        path.TextChanged += (_, _) => { if (!submitted) draft.ScriptPath = path.Text.Trim(); };
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            if (submitted || string.IsNullOrWhiteSpace(draft.Name)) return;
            var deferral = args.GetDeferral();
            try
            {
                submitted = true;
                dialog.IsPrimaryButtonEnabled = false;
                name.IsReadOnly = path.IsReadOnly = true;
                if (!ManualTargetCurrent(target) || !VM.IsCurrentEditor(target.Editor) || !VM.IsCurrentEditor(library) ||
                    library.Document.Revision != target.Revision || !library.IsNew || !ReferenceEquals(library.Draft, draft))
                {
                    note.Text = "时段、通道或任务库已变化，未提交。请复制草稿，重新读取后再添加。";
                    return;
                }
                await VM.SaveTaskAsync(library);
                accepted = true;
                args.Cancel = false;
            }
            catch (Exception error)
            {
                FailureLog.Write("daily-plan.manual-task", error);
                note.Text = "未能确认任务保存结果，未加入排期。请复制草稿并核对原操作和任务库，避免重复创建。";
            }
            finally { deferral.Complete(); }
        };

        var result = await DialogHelper.ShowAsync(dialog);
        if (!accepted || !IsLoaded || _loadGeneration != target.Generation) return ManualResult.None;
        if (result != ContentDialogResult.Primary) return ManualResult.LibraryOnly;
        try
        {
            if (!TryAppendManualTask(target, library, draft)) return ManualResult.LibraryOnly;
        }
        catch (Exception error)
        {
            FailureLog.Write("daily-plan.manual-append", error);
            return ManualResult.LibraryOnly;
        }
        Render();
        return ManualResult.Added;
    }

    private void ReportManualResult(ManualResult result)
    {
        if (result == ManualResult.Unavailable)
            Inform("暂时无法手动添加", Dirty ? "请先保存当前排期，再手动添加脚本。" : "请重新核对时段和通道后再添加。");
        else if (result == ManualResult.LibraryOnly)
            Inform("任务已保存到任务库", "未添加到队列。请核对时段和通道，重新读取后选择已保存的任务。");
        else if (result == ManualResult.Added)
            Inform("任务已添加到当前排期草稿", "任务已保存到任务库。请保存排期以生效，撤销本次添加会保留任务库中的任务。",
                InfoBarSeverity.Success);
    }

    private bool TryAppendManualTask(ManualTarget target, TaskLibrarySession library, TaskConfig draft)
    {
        // AcceptSaved checks the returned ID, submitted fields and version. Never look up the new task by name.
        var id = library.SelectedId;
        if (!ManualTargetCurrent(target) || !VM.IsCurrentEditor(library) || !ReferenceEquals(library.Draft, draft) ||
            library.IsNew || library.IsDirty || string.IsNullOrWhiteSpace(id) || library.Document.Revision != target.Revision + 1 ||
            target.Editor.Document.Library.Any(task => Ids.Equals(task.Id, id))) return false;
        var next = VM.CreateCalendarEditor();
        if (!VM.IsCurrentEditor(next) || next.Document.Revision != library.Document.Revision ||
            next.SourceKey(target.Rule) != target.Source || next.Document.Library.Count(task => Ids.Equals(task.Id, id)) != 1 ||
            !next.Document.Library.Any(task => Ids.Equals(task.Id, id) && !task.Archived && task.Task.IsScriptTask)) return false;

        // Work on the fresh copy. Only a successful single edit can replace the board or consume undo history.
        var changed = next.TryEdit(target.Rule, slots =>
        {
            if (!MatchesManualSlot(target, slots, _slotIndex)) return false;
            if (target.SlotId is null) slots.Add(new CalendarSlot());
            var slot = slots[target.SlotId is null ? 0 : _slotIndex];
            var queue = FindQueue(slot, target.Channel);
            if (queue is null)
            {
                queue = new CalendarQueue { ChannelId = target.Channel };
                slot.Queues.Add(queue);
            }
            if (queue.Entries.Any(entry => Ids.Equals(entry.TaskId, id))) return false;
            queue.Entries.Add(new CalendarEntry { TaskId = id, Enabled = true });
            return true;
        });
        if (!changed) return false;
        _editor = next;
        _document = next.Document;
        _collapsed.Remove(target.Channel);
        return true;
    }
}
