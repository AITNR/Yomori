// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Editing;
using Yomori.ViewModels;

namespace Yomori.Views;

public sealed partial class TaskEditorControl : UserControl
{
    private bool _syncing;

    private bool _isPageLoaded;

    private long _loadGeneration;

    private bool _syncingExpander;

    private TaskConfig? _expanderTask;

    private readonly Dictionary<TaskConfig, DetailExpandState> _expanderMemory = new();

    private readonly record struct DetailExpandState(bool Basic, bool Judge, bool Advanced, bool Subtask);

    public TaskEditorControl()
    {
        InitializeComponent();
        TimeoutActionBox.ItemsSource = VM.TimeoutActionItems.Select(item => item.Key == TimeoutActions.StopAll
            ? new KeyValuePair<string, string>(item.Key, "结束脚本并停止当前通道队列") : item).ToArray();
        WaitModeBox.ItemsSource = VM.WaitModeItems;
        FormHost.Loaded += (_, _) => WireDetailDirtyTracking();
        Loaded += (_, _) => { _loadGeneration++; _isPageLoaded = true; };
        Unloaded += (_, _) => { _loadGeneration++; _isPageLoaded = false; _scriptTransfer?.Cancel(); };
    }

    private bool IsCurrentPage(long generation) =>
        generation == _loadGeneration && _isPageLoaded;

    private bool CommitPendingFormEdits()
    {
        if (!_isPageLoaded)
        {
            return true;
        }

        if (FormHost is not null && FormHost.DataContext is TaskConfig task)
        {
            foreach (var box in FindDescendants<TextBox>(FormHost))
            {
                // 跳过 NumberBox 内部的输入子控件，NumberBox 走下方专用数值解析提交
                if (IsInsideNumberBox(box))
                {
                    continue;
                }
                box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            }

            if (task.IsScriptTask)
            {
                if (_settingsGroup == "host")
                {
                    if (!TryPolicyNumber(TimeoutBox, 0, 10080, out var minutes)) return false;
                    task.TimeoutMinutes = minutes;
                    if (task.CanEditStallOptions)
                    {
                        if (!TryPolicyNumber(StallSecondsBox, 60, 3600, out var seconds)) return false;
                        if (task.PreviewStallSeconds != null || seconds != 60) task.PreviewStallSeconds = seconds;
                    }
                }
                CommitNumberBoxText(ConfirmEnterBox, v => task.ConfirmEnterDelaySeconds = (int)Math.Max(0, Math.Round(v)));
            }
        }

        if (_editingSubtaskDraft is not null && _editingSubtaskParent is not null && SubtaskFormHost is not null)
        {
            foreach (var box in FindDescendants<TextBox>(SubtaskFormHost))
            {
                if (IsInsideNumberBox(box))
                {
                    continue;
                }
                box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            }
            CommitNumberBoxText(SubtaskDelayBox, v => _editingSubtaskDraft.DelaySeconds = (int)Math.Clamp(Math.Round(v), 0, 3600));
            if (!TryCommitSubtaskEditor()) return false;
        }
        return true;
    }

    private static bool IsInsideNumberBox(DependencyObject element)
    {
        var current = VisualTreeHelper.GetParent(element);
        while (current is not null)
        {
            if (current is NumberBox)
            {
                return true;
            }
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    private bool TryPolicyNumber(NumberBox box, int min, int max, out int value)
    {
        var text = FindFirstTextBox(box)?.Text ?? box.Value.ToString();
        if (int.TryParse(text, out value) && value >= min && value <= max) return true;
        ShowToggleNotice($"{box.Header} 需要 {min} 至 {max} 的整数。", "知道了", null);
        box.Focus(FocusState.Programmatic);
        return false;
    }

    private static void CommitNumberBoxText(NumberBox? numberBox, Action<double> apply)
    {
        if (numberBox is null)
        {
            return;
        }

        var inner = FindFirstTextBox(numberBox);
        if (inner is not null && !string.IsNullOrWhiteSpace(inner.Text) &&
            double.TryParse(inner.Text.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.CurrentCulture, out var parsed) &&
            !double.IsNaN(parsed))
        {
            numberBox.Value = parsed;
            apply(parsed);
        }
        else if (!double.IsNaN(numberBox.Value))
        {
            apply(numberBox.Value);
        }
    }

    internal ITaskPage VM => App.TaskPage;

    private void OnAddSubtaskClick(object sender, RoutedEventArgs e)
    {
        if (EditorTask is not { IsFinishTask: false } parent || VM.IsRunning)
        {
            ShowToggleNotice("请先停止执行，并选择一个父任务。", "知道了", null);
            return;
        }

        if (!CommitPendingFormEdits()) return;
        var created = AddLibraryStep(parent);
        if (created is null)
        {
            ShowToggleNotice("子任务未能保存，请检查是否正在执行。", "知道了", null);
            return;
        }

        var index = parent.Subtasks.IndexOf(created);
        BeginSubtaskEdit(parent, created, index);
    }

    private static TextBox? FindFirstTextBox(DependencyObject root)
    {
        if (root is TextBox box)
        {
            return box;
        }

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var found = FindFirstTextBox(VisualTreeHelper.GetChild(root, i));
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    // ---------------- 子任务内联编辑（P0-C1，无 ContentDialog / Flyout） ----------------

    private TaskConfig? _editingSubtaskParent;

    private SubtaskConfig? _editingSubtaskDraft;

    private SubtaskConfig? _editingSubtaskSource;

    private SubtaskConfig? _editingSubtaskExpected;

    // A new identity for every subtask editing session; stale screenshot/picker results cannot cross drafts.
    private object? _editingSubtaskToken;

    private int _editingSubtaskIndex = -1;

    private void BeginSubtaskEdit(TaskConfig parent, SubtaskConfig source, int index)
    {
        if (index < 0 || index >= parent.Subtasks.Count || !ReferenceEquals(parent.Subtasks[index], source)) return;
        SubtaskKindBox.SelectedIndex = -1;
        _editingSubtaskParent = parent;
        _editingSubtaskSource = source;
        _editingSubtaskExpected = source.Clone();
        _editingSubtaskToken = new object();
        _editingSubtaskDraft = source.Clone();
        _editingSubtaskIndex = index;

        SubtaskFormHost.DataContext = _editingSubtaskDraft;
        SubtaskKindBox.SelectedIndex = GetSubtaskKindIndex(source);
        SubtaskFormHost.Visibility = Visibility.Visible;
        FormHost.Visibility = Visibility.Collapsed;

        BreadcrumbBar.Visibility = Visibility.Visible;

        BreadcrumbParentButton.Content = parent.DisplayName;
        BreadcrumbSubtaskText.Text = $"子任务 {Math.Max(1, index + 1)}";
        FocusSubtaskName();
        PlayDetailTransition();
    }

    private void FocusSubtaskName()
    {
        var generation = _loadGeneration;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsCurrentPage(generation) || _editingSubtaskDraft is null)
            {
                return;
            }
            var box = FindFirstTextBox(SubtaskFormHost);
            if (box is not null)
            {
                box.Focus(FocusState.Programmatic);
                box.SelectAll();
            }
        });
    }

    private void EndSubtaskEdit(bool commit = true)
    {
        if (commit && _editingSubtaskParent is not null && _editingSubtaskDraft is not null)
        {
            if (!TryCommitSubtaskEditor()) return;
        }
        _editingSubtaskParent = null;
        _editingSubtaskDraft = null;
        _editingSubtaskSource = null;
        _editingSubtaskExpected = null;
        _editingSubtaskToken = null;
        _editingSubtaskIndex = -1;
        SubtaskImageEditorHost.Content = null;
        SubtaskFormHost.DataContext = null;
        SubtaskFormHost.Visibility = Visibility.Collapsed;
        BreadcrumbBar.Visibility = Visibility.Collapsed;

        SyncForm();
        PlayDetailTransition();
    }

    private void CommitSubtaskEditor() => TryCommitSubtaskEditor();

    private bool TryCommitSubtaskEditor()
    {
        if (_editingSubtaskParent is not { } parent || _editingSubtaskDraft is not { } draft)
        {
            return true;
        }

        draft.Sanitize();
        return _editingSubtaskSource is { } source && SaveSubtaskDraft(parent, source, draft, expected: _editingSubtaskExpected, token: _editingSubtaskToken);
    }

    private bool SaveSubtaskDraft(TaskConfig parent, SubtaskConfig source, SubtaskConfig draft, SubtaskConfig? expected, object? token)
    {
        var index = parent.Subtasks.IndexOf(source);
        var correlation = NewEditId();
        if (!IsEditorTarget(parent) || index < 0)
        {
            FailureLog.Write("task-edit.subtask-editor-target-missing", correlation: correlation, level: FailureLog.Level.Warning);
            ShowEditFailure("子任务已不存在，无法保存草稿", correlation);
            return false;
        }

        var current = parent.Subtasks[index];
        if (SameSubtask(current, draft)) return true;
        if (expected is not null && !SameSubtask(current, expected))
        {
            FailureLog.Write("task-edit.subtask-editor-retry-conflict", correlation: correlation, level: FailureLog.Level.Warning);
            ShowEditFailure("子任务配置已更新，无法重试旧草稿", correlation);
            return false;
        }
        var updated = parent.Subtasks.ToList();
        updated[index] = draft.Clone();
        // Freeze the exact displayed base before the command can refresh the projection on failure.
        var retryDraft = draft.Clone();
        var retryBase = (expected ?? current).Clone();
        var generation = _loadGeneration;
        if (!SaveSubtasksWithUndo(parent, updated, correlation, token))
        {
            ShowToggleNotice($"子任务未能保存。诊断编号 {correlation}", "重试",
                () =>
                {
                    if (IsCurrentPage(generation) && ReferenceEquals(parent, _editingSubtaskParent) &&
                        ReferenceEquals(source, _editingSubtaskSource) && ReferenceEquals(draft, _editingSubtaskDraft))
                        SaveSubtaskDraft(parent, source, retryDraft, retryBase, token);
                });
            return false;
        }
        return true;
    }

    private static bool SameSubtask(SubtaskConfig left, SubtaskConfig right) => TaskEditHistory.SameSubtask(left, right);

    private bool SaveSubtasksWithUndo(TaskConfig parent, List<SubtaskConfig> updated, string? correlation = null, object? token = null)
    {
        if (!IsEditorTarget(parent) || (token is not null && !ReferenceEquals(token, _editingSubtaskToken))) return false;
        var previous = parent.Subtasks.ToList();
        parent.Subtasks = updated;
        RecordLibraryUndo(parent, previous);

        // 表单和截图保存会用草稿副本替换这一行。只跟进本次已确认的替换。
        if (ReferenceEquals(_editingSubtaskParent, parent) && _editingSubtaskSource is { } source)
        {
            var index = previous.IndexOf(source);
            if (index >= 0 && index < updated.Count && updated.Count == previous.Count && updated[index].Id == source.Id)
            {
                _editingSubtaskSource = updated[index];
                _editingSubtaskExpected = updated[index].Clone();
            }
        }
        return true;
    }

    private void OnSubtaskEditorChanged(object sender, RoutedEventArgs e) => CommitSubtaskEditor();

    private void OnSubtaskEditorKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            CommitSubtaskEditor();
            e.Handled = true;
        }
    }

    private void OnSubtaskDelayChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
        => CommitSubtaskEditor();

    private void OnSubtaskEditorToggled(object sender, RoutedEventArgs e) => CommitSubtaskEditor();

    private static int GetSubtaskKindIndex(SubtaskConfig step) => step.Kind == SubtaskConfig.ScriptKind
        ? 3
        : step.Locator switch { "template" => 1, "uia" => 2, _ => 0 };

    private void OnSubtaskKindChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_editingSubtaskDraft is not { } draft || SubtaskKindBox.SelectedIndex is < 0 or > 3)
        {
            return;
        }

        var index = SubtaskKindBox.SelectedIndex;
        var isScript = index == 3;
        SubtaskScriptPathRow.Visibility = isScript ? Visibility.Visible : Visibility.Collapsed;
        SubtaskArgsBox.Visibility = SubtaskScriptPathRow.Visibility;
        SubtaskProfilePanel.Visibility = index is 1 or 2 ? Visibility.Visible : Visibility.Collapsed;
        SubtaskImageEditorHost.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        SubtaskImageEditorHost.Content = null;
        if (index == 1)
        {
            var generation = _loadGeneration;
            var token = _editingSubtaskToken;
            var editor = BuildGuiImageEditor(annotated: false, applyProfile: (source, asset) =>
            {
                if (!IsCurrentPage(generation) || !ReferenceEquals(token, _editingSubtaskToken) ||
                    !ReferenceEquals(_editingSubtaskDraft, draft) || draft.Locator != "template"
                    || !ReferenceEquals(SubtaskImageEditorHost.Content, source))
                {
                    return;
                }

                draft.ProfilePath = asset.Leaf;
                draft.ReplayAsset = asset;
                CommitSubtaskEditor();
            });
            SubtaskImageEditorHost.Content = editor;
        }

        if (index != GetSubtaskKindIndex(draft))
        {
            // The previous mode and its in-memory asset remain in the undo snapshot.
            if (draft.ReplayAsset is { Published: false }) draft.ProfilePath = string.Empty;
            draft.Kind = isScript ? SubtaskConfig.ScriptKind : SubtaskConfig.GuiClickKind;
            if (!isScript)
            {
                draft.Locator = index switch { 1 => "template", 2 => "uia", _ => "annotated" };
            }
            CommitSubtaskEditor();
        }

        UpdateSubtaskScreenshotPanel(index == 0 ? draft : null);
    }

    private async void OnBrowseSubtaskProfile(object sender, RoutedEventArgs e)
    {
        if (_editingSubtaskDraft is not { Kind: SubtaskConfig.GuiClickKind } draft)
        {
            return;
        }

        var generation = _loadGeneration;
        var locator = draft.Locator;
        var original = draft.ProfilePath;
        var token = _editingSubtaskToken;
        var path = await DialogHelper.PickOpenFileAsync(("定位配置", ".json"));
        if (App.MainWindow is not { } window || !await DialogHelper.ToUiThreadAsync(window)) return;
        if (string.IsNullOrEmpty(path) || !IsCurrentPage(generation) || !ReferenceEquals(_editingSubtaskDraft, draft)
            || draft.Kind != SubtaskConfig.GuiClickKind || draft.Locator != locator || draft.ProfilePath != original ||
            !ReferenceEquals(token, _editingSubtaskToken))
        {
            return;
        }

        if (locator == "template")
        {
            bool Current() => IsCurrentPage(generation) && ReferenceEquals(_editingSubtaskDraft, draft) &&
                draft.Kind == SubtaskConfig.GuiClickKind && draft.Locator == locator && draft.ProfilePath == original &&
                ReferenceEquals(token, _editingSubtaskToken);
            try
            {
                var asset = await GuiProfileArtifactStore.PickedTemplateAsync(path, async expected =>
                {
                    if (!await DialogHelper.ToUiThreadAsync(window) || !Current()) return null;
                    if (await DialogHelper.ShowMessageAsync("选择模板原图", $"请确认并选择配置所用的图片。\n{expected}",
                        "取消", "选择图片") != ContentDialogResult.Primary) return null;
                    return await DialogHelper.PickOpenFileAsync(("PNG", ".png"), ("JPEG", ".jpg"), ("JPEG", ".jpeg"));
                });
                if (asset == null || !await DialogHelper.ToUiThreadAsync(window) || !Current()) return;
                draft.ProfilePath = asset.Leaf;
                draft.ReplayAsset = asset;
            }
            catch (Exception ex)
            {
                if (ex is OperationCanceledException) return;
                FailureLog.Write("task-edit.template-import", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                if (await DialogHelper.ToUiThreadAsync(window) && Current())
                    ShowToggleNotice(ex is InvalidDataException && ex.Message == Yomori.Contracts.ReplayImportFormat.TooLarge
                        ? ex.Message : "无法导入模板，请核对 V2 配置、图片大小和选中的原图。原件及草稿已保留。", "知道了", null);
                return;
            }
        }
        else draft.ProfilePath = path;
        CommitSubtaskEditor();
    }

    private async void OnBrowseSubtaskScript(object sender, RoutedEventArgs e)
    {
        if (_editingSubtaskDraft is not { } draft)
        {
            return;
        }

        var generation = _loadGeneration;
        var token = _editingSubtaskToken;
        var path = await DialogHelper.PickOpenFileAsync(
            ("脚本文件", ".exe"),
            ("脚本文件", ".bat"),
            ("脚本文件", ".cmd"),
            ("脚本文件", ".py"),
            ("所有文件", "."));
        if (App.MainWindow is not { } window || !await DialogHelper.ToUiThreadAsync(window)) return;

        // 选文件期间草稿可能已被关闭、或换成了另一条子任务：认准同一个对象再写。
        // 跨 await 直接读字段会把路径写到别的子任务上（也可能撞空引用）。
        if (string.IsNullOrEmpty(path) || !IsCurrentPage(generation) || !ReferenceEquals(_editingSubtaskDraft, draft)
            || draft.Kind != SubtaskConfig.ScriptKind || !ReferenceEquals(token, _editingSubtaskToken))
        {
            return;
        }

        draft.ScriptPath = path;
        if (string.IsNullOrWhiteSpace(draft.Name))
        {
            draft.Name = Path.GetFileNameWithoutExtension(path);
        }
        CommitSubtaskEditor();
    }

    private void OnSubtaskRowClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SubtaskConfig step })
        {
            return;
        }

        var parent = EditorTask;
        if (parent is null)
        {
            FailureLog.Write("task-edit.subtask-open-missing-parent", level: FailureLog.Level.Warning);
            return;
        }

        if (!CommitPendingFormEdits()) return;
        var index = parent.Subtasks.IndexOf(step);
        if (index < 0) return;

        BeginSubtaskEdit(parent, step, index);
    }

    private void OnDeleteSubtaskClick(object sender, RoutedEventArgs e)
    {
        if (_editingSubtaskParent is not { } parent || _editingSubtaskSource is not { } source) return;
        var index = parent.Subtasks.IndexOf(source);
        if (index < 0)
        {
            return;
        }

        var updated = parent.Subtasks.ToList();
        updated.RemoveAt(index);
        if (!SaveSubtasksWithUndo(parent, updated, token: _editingSubtaskToken))
        {
            ShowToggleNotice("子任务未能删除，请停止执行后重试。", "知道了", null);
            return;
        }

        EndSubtaskEdit(commit: false);
    }

    private void OnBreadcrumbParentClick(object sender, RoutedEventArgs e) => EndSubtaskEdit();

    private void MoveEditingSubtask(int delta)
    {
        // Alt+方向键不触发失焦。先取回输入框、数字框和草稿，再获取保存后的行实例。

        if (_editingSubtaskParent is not { } parent || _editingSubtaskSource is not { } item) return;
        var index = parent.Subtasks.IndexOf(item);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= parent.Subtasks.Count) return;
        if (LibraryOwner is not null)
        {
            // 任务库按钮只更新工作副本，交给任务库自己的保存入口。
            if (!IsEditorTarget(parent)) return;
            var updated = parent.Subtasks.ToList();
            updated.RemoveAt(index);
            updated.Insert(target, item);
            if (!SaveSubtasksWithUndo(parent, updated, token: _editingSubtaskToken)) return;
            BeginSubtaskEdit(parent, item, target);
            return;
        }
    }

    // ---------------- 保存错误和停止提示 ----------------

    private Action? _toggleNoticeAction;

    private void ShowToggleNotice(string message, string actionText, Action? action)
    {
        var generation = _loadGeneration;
        if (!DispatcherQueue.HasThreadAccess)
        {
            if (!DispatcherQueue.TryEnqueue(() =>
                {
                    if (generation == _loadGeneration) ShowToggleNotice(message, actionText, action);
                }))
                FailureLog.Write("task-edit.notice-dispatch-rejected");
            return;
        }
        if (!IsCurrentPage(generation)) return;
        _toggleNoticeAction = action;
        ToggleNoticeBar.Message = message;
        if (ToggleNoticeBar.ActionButton is Button button)
        {
            button.Content = actionText;
        }
        ToggleNoticeBar.IsOpen = true;
    }

    private void OnToggleNoticeActionClicked(object sender, RoutedEventArgs e)
    {
        ToggleNoticeBar.IsOpen = false;
        _toggleNoticeAction?.Invoke();
    }

    private static string NewEditId() => Guid.NewGuid().ToString("N")[..12];

    private void ShowEditFailure(string message, string correlation) =>
        ShowToggleNotice($"{message}。诊断编号 {correlation}", "查看日志", () => VM.Navigate("logs"));

    /// <summary>
    /// 把 UI 动作投递回主窗口的 UI 线程（fire-and-forget）。
    /// <para>WinUI 3 没有 SynchronizationContext：<c>await File.WriteAllTextAsync</c> 之类
    /// 不捕获上下文的 await 之后续体可能落到 ThreadPool，直接访问控件会抛 COMException 0x8001010E。</para>
    /// <para>记录队列拒绝和回调异常，避免 fire-and-forget 产生未观察异常。</para>
    /// </summary>
    private static void DispatchToUi(Action action)
    {
        var queue = App.MainWindow?.DispatcherQueue;
        if (queue is null)
        {
            FailureLog.Write("task-edit.ui-queue-missing", level: FailureLog.Level.Warning);
            return;
        }
        if (queue.HasThreadAccess)
        {
            Invoke();
            return;
        }

        if (!queue.TryEnqueue(Invoke))
            FailureLog.Write("task-edit.ui-dispatch-rejected", level: FailureLog.Level.Warning);

        void Invoke()
        {
            try { action(); }
            catch (Exception ex) { FailureLog.Write("task-edit.ui-callback", ex); }
        }
    }

    /// <summary>
    /// 把带返回值的 UI 动作投递回 UI 线程并等待结果。
    /// <para>BitmapImage 是 DependencyObject，必须在 UI 线程创建；SetSourceAsync 也必须在 UI 线程
    /// 发起，先取回 IAsyncAction 再 await，避免续体回线程不确定性。</para>
    /// </summary>
    private static Task<T> RunOnUiThreadAsync<T>(Func<T> action)
    {
        var queue = App.MainWindow?.DispatcherQueue;
        if (queue is null)
        {
            FailureLog.Write("tasks-page.dispatch-unavailable", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return Task.FromException<T>(new InvalidOperationException("UI 线程队列不可用。"));
        }

        if (queue.HasThreadAccess)
        {
            try { return Task.FromResult(action()); }
            catch (Exception ex) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.forwarded.tasks-page-xaml.run-on-ui-thread-as.23b4c42b", handledRoute: true);
                return Task.FromException<T>(ex);
            }
        }

        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!queue.TryEnqueue(() =>
            {
                try { completion.TrySetResult(action()); }
                catch (Exception ex) {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.forwarded.tasks-page-xaml.run-on-ui-thread-as.941db1b9", handledRoute: true);
                    completion.TrySetException(ex);
                }
            }))
        {
            FailureLog.Write("tasks-page.dispatch-rejected", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            completion.TrySetException(new InvalidOperationException("UI 线程队列已关闭。"));
        }
        return completion.Task;
    }

    private static Task RunOnUiThreadAsync(Action action) =>
        RunOnUiThreadAsync(() => { action(); return true; });

    private Expander BuildGuiImageEditor(bool annotated, Action<Expander, ReplayDraft> applyProfile)
    {
        var editor = new StackPanel { Spacing = 8 };
        var expander = new Expander
        {
            Header = "从图片创建定位配置", Content = editor,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        var feedback = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var process = new TextBox { Header = "目标进程名", PlaceholderText = "例如 TRRAS.exe" };
        var title = new TextBox { Header = "窗口标题包含（可选）" };
        var help = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var pick = new Button { Content = "选择图片…" };
        var scan = new Button { Content = "识别红圈", IsEnabled = false };
        var undo = new Button { Content = "撤销上一个点", IsEnabled = false };
        var clear = new Button { Content = "清空标记", IsEnabled = false };
        var removeMark = new ComboBox { PlaceholderText = "选择要移除的标记", Width = 200, HorizontalAlignment = HorizontalAlignment.Left };
        var remove = new Button { Content = "移除所选标记", IsEnabled = false };
        var save = new Button { Content = "导出定位配置…", IsEnabled = false };

        // 按钮改成横向两行：原来竖着一列吃掉约 150px 宽，预览只能缩到 275×215，
        // 红圈在图上就几个像素，根本点不准。横向铺开后预览能占到 460 宽。
        var rowActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var button in new UIElement[] { pick, scan, undo, clear }) rowActions.Children.Add(button);
        var rowMarks = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        rowMarks.Children.Add(removeMark);
        rowMarks.Children.Add(remove);
        // 导出按钮单独一行且**任何模式都可见**（模板模式也要导出配置）——
        // 放进 rowMarks 会跟着标注专用按钮一起被藏掉。
        var rowSave = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        rowSave.Children.Add(save);

        // 放大 / 滚动：先整图适应 460×320 的框，再让用户自己放大到 8× 看细节（Ctrl+滚轮也行）。
        var zoom = new Slider
        {
            Minimum = 1, Maximum = 8, StepFrequency = 0.5, Value = 1, Width = 150,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var zoomText = new TextBlock { Text = "1×", FontSize = 12, Width = 40, VerticalAlignment = VerticalAlignment.Center };
        var zoomOut = new Button { Content = "－", FontSize = 12, Padding = new Thickness(10, 2, 10, 2) };
        var zoomIn = new Button { Content = "＋", FontSize = 12, Padding = new Thickness(10, 2, 10, 2) };
        var zoomFit = new Button { Content = "适应窗口", FontSize = 12 };
        var zoomOne = new Button { Content = "1:1", FontSize = 12 };
        var rowZoom = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        foreach (var element in new FrameworkElement[] { zoomOut, zoom, zoomIn, zoomText, zoomFit, zoomOne }) rowZoom.Children.Add(element);

        var preview = new Canvas { HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed };
        var image = new Image { Stretch = Stretch.Fill, IsHitTestVisible = false };
        var overlay = new Canvas { IsHitTestVisible = false };
        preview.Children.Add(image);
        preview.Children.Add(overlay);
        preview.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        // 放大后图片会超出对话框 → 套一层 ScrollViewer 让用户拖着看，而不是被裁掉。
        var previewHost = new ScrollViewer
        {
            Content = preview,
            MaxWidth = 470,
            MaxHeight = 330,
            HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Auto,
            VerticalScrollMode = ScrollMode.Auto,
            ZoomMode = ZoomMode.Disabled,
            Visibility = Visibility.Collapsed,
        };
        var marks = new List<double[]>();
        string? path = null;
        byte[]? pixels = null;
        int width = 0, height = 0;
        double fitScale = 1, zoomFactor = 1;
        bool busy = false;

        // 预览尺寸 = 原图尺寸 × 适应比例 × 放大倍数。标记存的是 0~1 比例，
        // 所以放大后位置自动跟着走，导出的数据不用改。
        void ApplySize()
        {
            if (width <= 0 || height <= 0) return;
            var scale = fitScale * zoomFactor;
            preview.Width = image.Width = width * scale;
            preview.Height = image.Height = height * scale;
            zoomText.Text = zoomFactor.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "×";
        }

        void Refresh()
        {
            help.Text = annotated
                ? "选择只包含目标窗口的截图，直接在预览上点选目标位置；点不准就放大（滑块 / Ctrl+滚轮 / 1:1）再点。图上已经画好红圈时，点「识别红圈」会把已有标记吸附到圈心。"
                : "选择裁剪好的按钮小图（应有明显纹理）。回放时在目标窗口内找图，未找到或结果有歧义时不点。";
            rowMarks.Visibility = annotated ? Visibility.Visible : Visibility.Collapsed;
            scan.Visibility = undo.Visibility = clear.Visibility = removeMark.Visibility = remove.Visibility = annotated ? Visibility.Visible : Visibility.Collapsed;
            rowZoom.Visibility = previewHost.Visibility = preview.Visibility = path is null ? Visibility.Collapsed : Visibility.Visible;
            removeMark.ItemsSource = Enumerable.Range(1, marks.Count).Select(i => $"标记 {i}").ToArray();
            removeMark.IsEnabled = !busy && annotated && marks.Count > 0;
            remove.IsEnabled = false;
            pick.IsEnabled = !busy;
            scan.IsEnabled = !busy && annotated && pixels is not null;
            undo.IsEnabled = clear.IsEnabled = !busy && annotated && marks.Count > 0;
            save.IsEnabled = !busy && path is not null && (!annotated || marks.Count > 0);
            overlay.Children.Clear();
            if (!annotated) return;
            for (var i = 0; i < marks.Count; i++)
            {
                var badge = new Border
                {
                    CornerRadius = new CornerRadius(10),
                    Width = 20, Height = 20,
                    Background = new SolidColorBrush(Microsoft.UI.Colors.Firebrick),
                    Child = new TextBlock
                    {
                        Text = (i + 1).ToString(), FontSize = 11,
                        Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    },
                };
                Canvas.SetLeft(badge, marks[i][0] * preview.Width - 10);
                Canvas.SetTop(badge, marks[i][1] * preview.Height - 10);
                overlay.Children.Add(badge);
            }
        }

        zoom.ValueChanged += (_, _) =>
        {
            zoomFactor = zoom.Value;
            ApplySize();
            Refresh();
        };
        zoomIn.Click += (_, _) => zoom.Value = Math.Min(zoom.Maximum, zoom.Value + 1);
        zoomOut.Click += (_, _) => zoom.Value = Math.Max(zoom.Minimum, zoom.Value - 1);
        zoomFit.Click += (_, _) => zoom.Value = zoom.Minimum;
        // 1:1 = 图片像素和屏幕像素 1:1。fitScale 可能极小（1080p 截图缩到 460 宽 ≈ 0.43），
        // 1/fitScale 有时超过滑块上限 —— Math.Clamp 兜住，宁可停在最大倍数。
        zoomOne.Click += (_, _) =>
        {
            if (width <= 0) return;
            zoom.Value = Math.Clamp(1 / fitScale, zoom.Minimum, zoom.Maximum);
        };
        // Ctrl+滚轮缩放：不按 Ctrl 就让外层 ScrollViewer 正常滚。
        // 必须在 Canvas 上吃掉（它是最内层），否则事件冒泡到 ScrollViewer 会变成滚动。
        preview.PointerWheelChanged += (_, e) =>
        {
            if (width <= 0) return;
            var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.LeftControl)
                | Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.RightControl);
            if ((ctrl & Windows.UI.Core.CoreVirtualKeyStates.Down) != Windows.UI.Core.CoreVirtualKeyStates.Down) return;
            var delta = e.GetCurrentPoint(preview).Properties.MouseWheelDelta;
            if (delta == 0) return;
            e.Handled = true;
            zoom.Value = Math.Clamp(zoom.Value * (delta > 0 ? 1.25 : 0.8), zoom.Minimum, zoom.Maximum);
        };
        pick.Click += async (_, _) =>
        {
            busy = true;
            Refresh();
            try
            {
                var selected = await DialogHelper.PickOpenFileAsync(("PNG", ".png"), ("JPEG", ".jpg"), ("JPEG", ".jpeg"));
                if (selected is null) return;
                var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(selected);
                using var stream = await file.OpenReadAsync();
                var (w, h, raster) = await GuiProfileArtifactStore.DecodeTemplateAsync(stream);
                var scale = Math.Min(1, Math.Min(460.0 / w, 320.0 / h));

                // BitmapImage 是 DependencyObject + SetSourceAsync 操作 UI 对象，必须在 UI 线程创建/发起。
                var bitmap = await RunOnUiThreadAsync(() => new Microsoft.UI.Xaml.Media.Imaging.BitmapImage());
                stream.Seek(0);
                var decode = await RunOnUiThreadAsync(() => bitmap.SetSourceAsync(stream));
                await decode;

                // 后面的属性赋值同样回 UI 线程。
                await RunOnUiThreadAsync(() =>
                {
                    image.Source = bitmap;
                    path = selected;
                    width = w;
                    height = h;
                    pixels = raster;
                    marks.Clear();
                    // 先落 width/height 再改缩放：ValueChanged 里 ApplySize 用的是这两个值，
                    // 顺序反了会按上一张图的尺寸算预览。
                    fitScale = scale;
                    zoomFactor = zoom.Value = zoom.Minimum;
                    ApplySize();
                    preview.Visibility = Visibility.Visible;
                    previewHost.Visibility = Visibility.Visible;
                    previewHost.ChangeView(0, 0, null, true);
                    feedback.Text = "";
                });
            }
            catch (Exception ex)
            {
                if (ex is OperationCanceledException) return;
                FailureLog.Write("task-edit.gui-image-read", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                DispatchToUi(() => feedback.Text = "无法读取图片，请选择不超过 1600 万像素的单帧 PNG 或 JPEG。");
            }
            finally { busy = false; DispatchToUi(Refresh); }
        };
        preview.PointerPressed += (_, e) =>
        {
            if (busy || !annotated || path is null || preview.Width <= 0 || preview.Height <= 0) return;
            var point = e.GetCurrentPoint(preview);
            if (!point.Properties.IsLeftButtonPressed) return;
            var x = point.Position.X / preview.Width;
            var y = point.Position.Y / preview.Height;
            if (marks.Count >= 32 || x < 0 || x >= 1 || y < 0 || y >= 1) return;
            marks.Add(new[] { x, y });
            // 立刻回一句「第几个点」：之前点了没任何文字反馈，用户会以为点击没生效。
            feedback.Text = $"已添加标记 {marks.Count}。点其它位置继续添加；点歪了用「撤销上一个点」。";
            Refresh();
        };
        scan.Click += async (_, _) =>
        {
            if (pixels is not { } raster) return;
            var w = width;
            var h = height;
            var manual = marks.Select(p => new[] { p[0], p[1] }).ToList();
            busy = true;
            Refresh();
            try
            {
                var found = await Task.Run(() => Yomori.Tools.GuiLocatorMath.FindRedMarks(raster, w, h));
                DispatchToUi(() =>
                {
                    // 以前这里无条件 marks.Clear() + AddRange(found)：只要图里没有红圈，
                    // 用户刚点的点就被抹掉，还弹一句「未找到可用红圈」—— 看着像点击无效。
                    // 现在分两种：没有手动点 → 追加所有候选；已有手动点 → 就近吸附，绝不清空。
                    if (found.Count == 0)
                    {
                        feedback.Text = manual.Count > 0
                            ? "图里没有识别到红圈（需要接近环形的纯红描边）。已点的标记保留，直接在预览上点准即可。"
                            : "图里没有识别到可用的红圈，请直接在预览上点选目标位置。";
                        return;
                    }
                    if (manual.Count == 0)
                    {
                        foreach (var candidate in found.Take(32)) marks.Add(candidate);
                        feedback.Text = $"找到 {found.Count} 个红圈候选，请核对；点错可撤销或单独移除。";
                        return;
                    }
                    // 吸附半径按图的大小走：小截图 24px 起，1080p 约 90px，避免抓到远处的圈。
                    // 吸附本身是纯数学（GuiLocatorMath.SnapMarks），冒烟里能直接断言「没吸上就保留原点」。
                    var limit = Yomori.Tools.GuiLocatorMath.SnapLimitPx(w, h);
                    var absorbed = Yomori.Tools.GuiLocatorMath.SnapMarks(manual, found, w, h, limit, out var snapped);
                    marks.Clear();
                    marks.AddRange(absorbed);
                    feedback.Text = snapped == 0
                        ? $"已点的 {marks.Count} 处附近没有红圈，标记保持原样。放大后直接在预览上点准即可。"
                        : snapped == marks.Count
                            ? $"已把 {snapped} 个标记吸附到红圈中心。"
                            : $"已把 {snapped} 个标记吸附到红圈中心，其余 {marks.Count - snapped} 个保持原样。";
                });
            }
            catch (Exception ex)
            {
                FailureLog.Write("task-edit.gui-image-find-red-marks", ex);
                DispatchToUi(() => feedback.Text = $"无法识别红圈：{ex.Message}");
            }
            finally { busy = false; DispatchToUi(Refresh); }
        };
        undo.Click += (_, _) => { if (marks.Count > 0) marks.RemoveAt(marks.Count - 1); Refresh(); };
        clear.Click += (_, _) => { marks.Clear(); Refresh(); };
        removeMark.SelectionChanged += (_, _) => remove.IsEnabled = !busy && removeMark.SelectedIndex >= 0;
        remove.Click += (_, _) =>
        {
            var index = removeMark.SelectedIndex;
            if (!busy && index >= 0 && index < marks.Count) marks.RemoveAt(index);
            Refresh();
        };
        save.Click += async (_, _) =>
        {
            if (busy || path is not { } selected || pixels is not { } reviewed) return;
            var priorProfile = _editingSubtaskDraft?.ProfilePath;
            var target = process.Text.Trim();
            if (target.Length == 0 || target.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                feedback.Text = "请填写目标进程名，不要填写路径。";
                return;
            }
            if (annotated && marks.Count == 0) return;
            var windowTitle = title.Text.Trim();
            busy = true;
            Refresh();
            try
            {
                var output = await DialogHelper.PickSaveFileAsync("gui-profile", ("定位配置", ".json"));
                if (output is null) return;
                if (string.Equals(Path.GetFullPath(output), Path.GetFullPath(selected), StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(Path.GetExtension(output), ".json", StringComparison.OrdinalIgnoreCase))
                {
                    feedback.Text = "请选择不同于原图的 .json 文件。";
                    return;
                }
                var profileMarks = marks.Select(p => new GuiProfileArtifactStore.Marker(p[0], p[1])).ToArray();
                var asset = await GuiProfileArtifactStore.CreateTemplateAsync(target, windowTitle, width, height, reviewed);
                await VM.ExportGuiImageProfileAsync(output, selected, target, windowTitle, width, height, annotated,
                    profileMarks, Guid.NewGuid().ToString("N")[..12]);

                DispatchToUi(() =>
                {
                    if (_editingSubtaskDraft?.ProfilePath != priorProfile) return;
                    applyProfile(expander, asset);
                    feedback.Text = "定位配置已导出。保存任务后，后台会保存独立的模板副本。";
                });
            }
            catch (Exception ex)
            {
                if (ex is OperationCanceledException) return;
                FailureLog.Write("task-edit.gui-image-profile-export", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                DispatchToUi(() => feedback.Text = ex is InvalidDataException && ex.Message == Yomori.Contracts.ReplayImportFormat.TooLarge
                    ? ex.Message : "无法导出定位配置或准备模板，请使用新文件名并核对图片。原件已保留。");
            }
            finally { busy = false; DispatchToUi(Refresh); }
        };
        foreach (var child in new UIElement[] { help, process, title, rowActions, rowMarks, rowSave, rowZoom, previewHost, feedback }) editor.Children.Add(child);
        Refresh();
        return expander;
    }

    private Storyboard? _detailStoryboard;

    private readonly Windows.UI.ViewManagement.UISettings _uiSettings = new();

    /// <summary>P1 动效：只在选中项切换时播，字段编辑不播。</summary>
    private void PlayDetailTransition()
    {
        _detailStoryboard?.Stop();

        if (!_uiSettings.AnimationsEnabled)
        {
            DetailContent.Opacity = 1;
            DetailTranslate.X = 0;
            return;
        }

        DetailContent.Opacity = 0;
        DetailTranslate.X = 8;

        var storyboard = new Storyboard();
        var opacity = new DoubleAnimation
        {
            To = 1,
            Duration = new Duration(TimeSpan.FromMilliseconds(180)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(opacity, DetailContent);
        Storyboard.SetTargetProperty(opacity, "Opacity");

        var slide = new DoubleAnimation
        {
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(180)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(slide, DetailTranslate);
        Storyboard.SetTargetProperty(slide, "X");

        storyboard.Children.Add(opacity);
        storyboard.Children.Add(slide);
        _detailStoryboard = storyboard;
        storyboard.Begin();

        var generation = _loadGeneration;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (IsCurrentPage(generation)) DetailScrollViewer.ChangeView(0, 0, null);
        });
    }

    private void ClearSubtaskEditState()
    {
        _editingSubtaskParent = null;
        _editingSubtaskDraft = null;
        _editingSubtaskSource = null;
        _editingSubtaskExpected = null;
        _editingSubtaskToken = null;
        _editingSubtaskIndex = -1;
        if (SubtaskFormHost is not null)
        {
            SubtaskImageEditorHost.Content = null;
            SubtaskFormHost.DataContext = null;
            SubtaskFormHost.Visibility = Visibility.Collapsed;
            BreadcrumbBar.Visibility = Visibility.Collapsed;

        }
    }

    private bool _libraryFieldDirty;
    private bool _detailDirty
    {
        get => _libraryFieldDirty;
        set
        {
            if (_libraryFieldDirty == value) return;
            _libraryFieldDirty = value;
            LibraryOwner?.TrackDraft();
        }
    }

    private void OnDetailTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_syncing)
        {
            // TextChanged from a programmatic form refresh can arrive after SyncForm returns.
            if (sender is TextBox { FocusState: not FocusState.Unfocused }) _detailDirty = true;
        }
    }

    private static IEnumerable<T> FindDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                yield return match;
            }

            foreach (var nested in FindDescendants<T>(child))
            {
                yield return nested;
            }
        }
    }

    private void WireDetailDirtyTracking()
    {
        foreach (var box in FindDescendants<TextBox>(FormHost))
        {
            box.TextChanged -= OnDetailTextChanged;
            box.TextChanged += OnDetailTextChanged;
            box.LostFocus -= OnDetailLostFocus;
            box.LostFocus += OnDetailLostFocus;
        }

        foreach (var combo in FindDescendants<ComboBox>(FormHost))
        {
            combo.SelectionChanged -= OnDetailSelectionChanged;
            combo.SelectionChanged += OnDetailSelectionChanged;
            combo.LostFocus -= OnDetailLostFocus;
            combo.LostFocus += OnDetailLostFocus;
        }

        foreach (var number in FindDescendants<NumberBox>(FormHost))
        {
            number.ValueChanged -= OnDetailValueChanged;
            number.ValueChanged += OnDetailValueChanged;
            number.LostFocus -= OnDetailLostFocus;
            number.LostFocus += OnDetailLostFocus;
        }
    }

    private void OnDetailSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncing)
        {
            if (sender is ComboBox { FocusState: not FocusState.Unfocused } or ComboBox { IsDropDownOpen: true }) _detailDirty = true;
        }
    }

    private void OnDetailValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (!_syncing)
        {
            if (sender.FocusState != FocusState.Unfocused) _detailDirty = true;
        }
    }

    private void OnDetailLostFocus(object sender, RoutedEventArgs e) { /* Dirty until the owning library saves. */ }

    private void OnScriptPathTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncing || EditorTask is not { } task)
        {
            return;
        }

        UpdatePathValidation(task);
    }

    private void UpdateTimeoutHint(string action)
    {
        TimeoutActionHint.Text = EditorTask?.TimeoutMinutes == 0
            ? "0 表示不限时。已保留超时动作，当前不会触发。"
            : action switch
        {
            TimeoutActions.SkipAndContinue => "保留脚本，继续当前队列。它可能与后续任务同时运行，停止队列也不会结束已跳过的脚本。",
            TimeoutActions.StopAll => "超时后结束当前脚本并停止本通道后续任务。其他通道继续执行。",
            _ => "强制结束并继续：超时后结束进程并执行下一项。",
        };
    }

    private void UpdatePathValidation(TaskConfig task, bool focusOnMissing = false)
    {
        var missing = task.IsScriptTask && !TaskCompatibilityGuard.IsLegacyMasTask(task)
                      && !string.IsNullOrWhiteSpace(task.ScriptPath)
                      && (task.ScriptProjectId is null || !ScriptRunsOnRemoteHost(task))
                      && !File.Exists(task.ScriptPath);
        if (!missing)
        {
            PathErrorHint.Visibility = Visibility.Collapsed;
            ScriptPathBox.ClearValue(Control.BorderBrushProperty);
            return;
        }

        PathErrorHint.Text = $"找不到文件：{task.ScriptPath}";
        PathErrorHint.Visibility = Visibility.Visible;
        ScriptPathBox.BorderBrush = (Brush)Application.Current.Resources["YomoriDangerSemanticBrush"];
        if (focusOnMissing && FormHost.Visibility == Visibility.Visible)
        {
            ScriptPathBox.Focus(FocusState.Programmatic);
        }
    }

    private void UpdateAdvancedModified(TaskConfig task)
    {
        var modified = task.IsScriptTask
                       && (task.ConfirmEnterDelaySeconds > 0
                           || !string.IsNullOrWhiteSpace(task.ProcessKeywordsText)
                           || !string.IsNullOrWhiteSpace(task.WindowKeywordsText)
                           || !string.IsNullOrWhiteSpace(task.LauncherProcess)
                           || !string.IsNullOrWhiteSpace(task.MainProcess)
                           || !string.IsNullOrWhiteSpace(task.GameProcess));
        AdvancedModifiedDot.Visibility = modified ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnDetailExpanderChanged(object sender, object e)
    {
        if (_syncingExpander || _expanderTask is not { } task)
        {
            return;
        }

        _expanderMemory[task] = CaptureExpanderState(task);
    }

    private DetailExpandState CaptureExpanderState(TaskConfig task) => new(
        BasicSection.IsExpanded,
        JudgeSection.IsExpanded,
        AdvancedRoot.IsExpanded,
        task.IsSubtaskExpanded);

    private void ApplyExpanderMemory(TaskConfig task)
    {
        if (_expanderTask is { } previous && !ReferenceEquals(previous, task))
        {
            _expanderMemory[previous] = CaptureExpanderState(previous);
        }

        _expanderTask = task;
        _syncingExpander = true;
        try
        {
            if (_expanderMemory.TryGetValue(task, out var state))
            {
                BasicSection.IsExpanded = state.Basic;
                JudgeSection.IsExpanded = state.Judge;
                AdvancedRoot.IsExpanded = state.Advanced;
                task.IsSubtaskExpanded = state.Subtask;
            }
            else
            {
                // 新任务默认：基础/完成判断/子任务展开，高级折叠。
                BasicSection.IsExpanded = true;
                JudgeSection.IsExpanded = true;
                AdvancedRoot.IsExpanded = false;
                task.IsSubtaskExpanded = true;
            }
        }
        finally
        {
            _syncingExpander = false;
        }
    }

    private void SyncForm()
    {
        if (EditorTask is not { } task || !ReferenceEquals(task, _settingsTask)) return;
        _syncing = true;
        try
        {
            FormHost.DataContext = task;
            LegacyTaskNotice.IsOpen = TaskCompatibilityGuard.IsLegacyMasTask(task);
            RefreshScriptSummary(task);
            TimeoutBox.Value = task.TimeoutMinutes;
            ConfirmEnterBox.Value = task.ConfirmEnterDelaySeconds;
            SelectByKey(TimeoutActionBox, task.TimeoutAction);
            SyncWaitMode(task);
            SelectByTag(ExternalLogViewBox, ExternalLogViews.Normalize(task.ExternalLogView));
            SelectByTag(ExternalLogEncodingBox, ExternalLogEncodings.Normalize(task.ExternalLogEncoding));
            ApplyExpanderMemory(task);
            UpdateTimeoutHint(task.TimeoutAction);
            UpdatePathValidation(task, focusOnMissing: _settingsGroup == "script" && task.ScriptProjectId is null);
            UpdateAdvancedModified(task);
            SyncSettingsSections(task);
            if (!TaskCompatibilityGuard.IsLegacyMasTask(task)) ReloadArgsForCurrentTask(false);
        }
        finally { _syncing = false; }
    }

    private static void SelectByTag(ComboBox? box, string tag)
    {
        if (box is null)
        {
            return;
        }

        for (var i = 0; i < box.Items.Count; i++)
        {
            if (box.Items[i] is ComboBoxItem { Tag: string itemTag } &&
                string.Equals(itemTag, tag, StringComparison.Ordinal))
            {
                box.SelectedIndex = i;
                return;
            }
        }

        if (box.Items.Count > 0)
        {
            box.SelectedIndex = 0;
        }
    }

    private static string? SelectedTag(SelectionChangedEventArgs e) =>
        e.AddedItems.Count > 0 && e.AddedItems[0] is ComboBoxItem { Tag: string tag } ? tag : null;

    private static void SelectByKey(ComboBox box, string key)
    {
        if (box.ItemsSource is not IEnumerable<KeyValuePair<string, string>> items)
        {
            return;
        }

        var index = 0;
        foreach (var item in items)
        {
            if (item.Key == key)
            {
                box.SelectedIndex = index;
                return;
            }

            index++;
        }

        box.SelectedIndex = 0;
    }

    private static string? SelectedKey(ComboBox box, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count > 0 && e.AddedItems[0] is KeyValuePair<string, string> pair)
        {
            return pair.Key;
        }

        return null;
    }

    private void OnTimeoutChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_syncing || !_isPageLoaded || EditorTask is null)
        {
            return;
        }

        if (args.NewValue is not (>= 0 and <= 10080) || args.NewValue != Math.Truncate(args.NewValue)) return;
        EditorTask.TimeoutMinutes = (int)args.NewValue;
        UpdateTimeoutHint(EditorTask.TimeoutAction);
    }

    private void OnConfirmEnterChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_syncing || !_isPageLoaded || EditorTask is null)
        {
            return;
        }

        EditorTask.ConfirmEnterDelaySeconds = (int)Math.Round(double.IsNaN(args.NewValue) ? 0 : args.NewValue);
    }

    private void OnTimeoutActionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || !_isPageLoaded || EditorTask is null)
        {
            return;
        }

        var key = SelectedKey((ComboBox)sender, e);
        if (key is not null)
        {
            EditorTask.TimeoutAction = key;
            UpdateTimeoutHint(key);
        }
    }

    private void OnWaitModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || !_isPageLoaded || EditorTask is null)
        {
            return;
        }

        var key = SelectedKey((ComboBox)sender, e);
        if (key is not null)
        {
            EditorTask.WaitMode = key;
            SyncWaitMode(EditorTask);
        }
    }

    private void SyncWaitMode(TaskConfig task)
    {
        var wasSyncing = _syncing;
        _syncing = true;
        try
        {
            SelectByKey(WaitModeBox, task.WaitMode);
            WaitKeywordBox.Visibility = task.UsesOkWindowMonitor ? Visibility.Collapsed : Visibility.Visible;
            OkWindowHint.Visibility = task.UsesOkWindowMonitor ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            _syncing = wasSyncing;
        }
    }

    // ---------------- 启动命令 / 参数：可写可下拉（AutoSuggestBox） ----------------
    //
    // ⚠️ 这块**曾经**用 `ComboBox IsEditable="True"`，实测"字能打上、一离开就变回空"：
    //    可编辑 ComboBox 的 Text 不随输入实时提交（只在回车/选项变化时更新），
    //    所以"内部 TextBox 的 TextChanged + 失焦保存"两条补救路径都必须成立才不丢字；
    //    再加上整体替换 ItemsSource 会清空 Text，回填又只能手写 —— 三个坑叠在一起。
    //    换成 AutoSuggestBox 后 Text 是普通 DP、双向绑到 Args，输入即落库，
    //    换脚本时由绑定负责恢复，不再需要任何"回填"代码。**不要再换回 ComboBox。**

    /// <summary>当前脚本可选的启动参数（换脚本时整体替换 —— 候选集本来就随脚本变）。</summary>
    private List<LaunchChoice> _argsChoices = new();

    private int _argsPresetRevision;

    /// <summary>识别依据（「已识别：M9A（依据 interface.json）」），没识别到就是兜底文案。</summary>
    private string _argsBasis = string.Empty;

    /// <summary>项目自己要求"手写补充"的说明（多实例、配置名之类）。</summary>
    private string _argsManualHint = string.Empty;

    /// <summary>
    /// 本次识别出的日志推荐值（勾了「同时套用推荐设置」或点「套用推荐值」才写进任务）。
    /// 为 null 表示没识别到 / 该项目没收录，此时不碰日志字段。
    /// </summary>
    private LaunchLogPlan? _argsLogPlan;

    /// <summary>
    /// 防重入：程序自己套用推荐值时，别把控件的变化当成"用户改了"。
    ///
    /// <para>与 <see cref="_suppressArgsEvents"/> 同类，但用途相反：那一个是防"用户操作被程序误判"，
    /// 这一个是防"程序写值被当成用户手改" —— 一旦误判，<c>ExternalLogTouched</c> 会被置位，
    /// 之后预设永远不再更新，用户会以为功能坏了。</para>
    /// </summary>
    private bool _suppressExternalLogEvents;

    /// <summary>防重入：程序自己换候选时不要把相关事件当成用户操作。</summary>
    private bool _suppressArgsEvents;

    /// <summary>箭头按钮弹出的候选列表（每次点都重建，用完即弃）。</summary>
    private Flyout? _argsFlyout;

    private void OnArgsBoxLoaded(object sender, RoutedEventArgs e) =>
        ReloadArgsForCurrentTask(autoFillPrimary: false);

    /// <summary>
    /// 用户输入。Args 已经由 <c>Text="{Binding Args, Mode=TwoWay}"</c> 落库，
    /// 这里只负责刷新说明行（命中 / 未命中的提示）。
    /// </summary>
    private void OnArgsTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressArgsEvents)
        {
            return;
        }

        RefreshArgsHint();
    }

    private void RefreshScriptAdaptationLibrary()
    {
        if (!_isPageLoaded || _argsFlyout is not null || _argsPresetRevision == LaunchPresetStore.Library.Rev) return;
        ReloadArgsForCurrentTask(autoFillPrimary: false);
        RefreshScriptSummary(EditorTask);
    }

    private void OnArgsDropClick(object sender, RoutedEventArgs e)
    {
        RefreshScriptAdaptationLibrary();
        var task = EditorTask;
        if (task is null)
        {
            return;
        }

        if (_argsChoices.Count == 0)
        {
            // 没有候选也要给个交代，不能点了没反应
            var empty = new Flyout
            {
                Content = new TextBlock
                {
                    Text = _argsBasis.Length > 0 ? _argsBasis : "这个脚本没有可选的启动参数，直接手写即可。",
                    TextWrapping = TextWrapping.Wrap,
                    MaxWidth = 320,
                },
            };
            empty.ShowAt(ArgsDropButton);
            return;
        }

        var panel = new StackPanel { Spacing = 2, MinWidth = 340 };
        foreach (var choice in _argsChoices)
        {
            var line = new StackPanel { Spacing = 1 };
            line.Children.Add(new TextBlock
            {
                Text = choice.Args.Length > 0 ? choice.Args : "（不带参数）",
                FontFamily = new FontFamily("Consolas"),
            });
            line.Children.Add(new TextBlock
            {
                Text = choice.Detail,
                FontSize = 11,
                Opacity = 0.65,
                TextWrapping = TextWrapping.Wrap,
            });

            var item = new Button
            {
                Tag = choice,
                Content = line,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(10, 6, 10, 6),
            };
            item.Click += OnArgsChoiceClick;
            panel.Children.Add(item);
        }

        _argsFlyout = new Flyout
        {
            Content = new ScrollViewer { Content = panel, MaxHeight = 420 },
        };
        _argsFlyout.Closed += (_, _) =>
        {
            _argsFlyout = null;
            RefreshScriptAdaptationLibrary();
        };
        _argsFlyout.ShowAt(ArgsDropButton);
    }

    private void OnArgsChoiceClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: LaunchChoice choice })
        {
            return;
        }

        ApplyChoice(choice);
        _argsFlyout?.Hide();
        _argsFlyout = null;
    }

    private void OnApplyRecommendedChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressArgsEvents || ApplyRecommendedCheck.IsChecked != true)
        {
            // 取消勾选不回滚：用户可能刚手调过完成判断，自动还原会把他的手改冲掉。
            return;
        }

        var task = EditorTask;
        var match = task is null ? null : LaunchPresetResolver.Match(_argsChoices, task.Args);
        if (match is not null)
        {
            ApplyChoice(match);
        }
    }

    /// <summary>把一条候选写进任务；界面上的 Text 会跟着 Args 由绑定更新。</summary>
    private void ApplyChoice(LaunchChoice choice)
    {
        var task = EditorTask;
        if (task is null)
        {
            return;
        }

        LaunchPresetResolver.Apply(
            choice, task, ApplyRecommendedCheck.IsChecked == true, _argsLogPlan, _argsPresetRevision);

        SyncWaitMode(task);
        RefreshArgsHint();
        RefreshProfileHints();
    }

    /// <summary>
    /// 重新识别 + 换候选。
    /// ⚠️ 这里**不碰 Text** —— 双向绑定负责在换任务时把 Args 显示出来；
    /// 只有"Args 为空"时才主动预填一条主推项（Apply 写 Args，绑定自然跟着变）。
    /// </summary>
    private void ReloadArgsForCurrentTask(bool autoFillPrimary)
    {
        var task = EditorTask;
        var saved = _suppressArgsEvents;
        _suppressArgsEvents = true;
        try
        {
            var library = LaunchPresetStore.Library;
            _argsPresetRevision = library.Rev;
            _argsChoices = new List<LaunchChoice>();
            _argsBasis = string.Empty;
            _argsManualHint = string.Empty;
            _argsLogPlan = null;

            var path = (task?.ScriptPath ?? string.Empty).Trim();
            var project = FindScriptProject(task, library);
            ArgsBox.IsEnabled = task is not null && (path.Length > 0 || project is not null);
            ApplyRecommendedCheck.IsEnabled = task is not null;
            // 没有候选时把箭头也停掉 —— 按钮点了没反应比灰着更让人困惑
            ArgsDropButton.IsEnabled = ArgsBox.IsEnabled;

            if (task is not null && (path.Length > 0 || project is not null))
            {
                var (resolution, profile) = project is not null
                    ? (LaunchPresetResolver.ForProject(library, project, path),
                        ScriptRunsOnRemoteHost(task) ? new LauncherProfile() : LaunchPresetStore.BuildProfile(path, library))
                    : LaunchPresetStore.Resolve(path, library);
                _argsChoices = LaunchPresetResolver.BuildChoices(resolution, profile, out var manualHint);
                _argsBasis = resolution.Basis;
                _argsManualHint = manualHint;
                _argsLogPlan = LaunchPresetResolver.ResolveLog(
                    library, resolution, profile, path, useKnownLogLocation: project is not null);
                ArgsDropButton.IsEnabled = _argsChoices.Count > 0;

                // 只在参数为空时才预填主推项：绝不因为换了脚本就重写用户已经填好的参数。
                if (autoFillPrimary && string.IsNullOrWhiteSpace(task.Args))
                {
                    var primary = LaunchPresetResolver.Primary(project is null ? _argsChoices :
                        _argsChoices.Where(choice => choice.Verified).ToList());
                    if (primary is not null)
                    {
                        LaunchPresetResolver.Apply(primary, task, ApplyRecommendedCheck.IsChecked == true,
                            _argsLogPlan, _argsPresetRevision);
                        SyncWaitMode(task);
                    }
                }
            }
        }
        finally
        {
            _suppressArgsEvents = saved;
        }

        RefreshArgsHint();
        RefreshProfileHints();
    }

    // ---------------------------------------------------------------- 外部日志推荐值

    /// <summary>
    /// 把推荐值写进任务的日志五项。
    ///
    /// <para>为什么写之前先清 <c>ExternalLogTouched</c>：点这个按钮的语义就是"回到推荐值"，
    /// 若保留"已自定义"标记，下一次重算又不会更新，用户会以为按钮没生效。</para>
    ///
    /// <para>无日志项目 / 目录没探测到：一个字段都不写，只刷状态行说明原因 ——
    /// 写一个不存在的路径会静默采集不到，比不启用更难查。</para>
    /// </summary>
    private void ApplyLogPlan()
    {
        var task = EditorTask;
        if (task is null || _argsLogPlan is null || !_argsLogPlan.Enabled || !_argsLogPlan.HasDirectory)
        {
            RefreshProfileHints();
            return;
        }

        var saved = _suppressExternalLogEvents;
        _suppressExternalLogEvents = true;
        try
        {
            task.ExternalLogTouched = false;
            task.ExternalLogEnabled = true;
            task.ExternalLogPath = _argsLogPlan.Directory;
            task.ExternalLogPattern = _argsLogPlan.Pattern;
            task.ExternalLogEncoding = _argsLogPlan.Encoding;
            task.ExternalLogFollowTail = _argsLogPlan.FollowTail;
            task.ExternalLogRecursive = _argsLogPlan.Recursive;
            if (_argsLogPlan.Keywords.Count > 0)
            {
                task.ExternalLogKeywords = new List<string>(_argsLogPlan.Keywords);
            }

            task.ExternalLogPresetId = _argsLogPlan.PresetId;
            task.ExternalLogRev = _argsPresetRevision;
            _syncing = true;
            try
            {
                SelectByTag(ExternalLogEncodingBox, ExternalLogEncodings.Normalize(task.ExternalLogEncoding));
            }
            finally
            {
                _syncing = false;
            }
        }
        finally
        {
            _suppressExternalLogEvents = saved;
        }

        RefreshProfileHints();
    }

    private void OnApplyLogPresetClick(object sender, RoutedEventArgs e) => ApplyLogPlan();

    private void OnRestoreLogPresetClick(object sender, RoutedEventArgs e) => ApplyLogPlan();

    /// <summary>用户在路径 / 模式 / 关键字上编辑结束，或在「末尾开始跟踪」上动过。</summary>
    private void OnExternalLogFieldEdited(object sender, RoutedEventArgs e) => MarkExternalLogTouched();

    private void OnExternalLogViewChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || !_isPageLoaded || EditorTask is not { } task)
        {
            return;
        }

        var tag = SelectedTag(e);
        if (!string.IsNullOrEmpty(tag))
        {
            task.ExternalLogView = tag;
        }
    }

    private void OnExternalLogEncodingChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || !_isPageLoaded || EditorTask is not { } task)
        {
            return;
        }

        var tag = SelectedTag(e);
        if (!string.IsNullOrEmpty(tag))
        {
            task.ExternalLogEncoding = tag;
            MarkExternalLogTouched();
        }
    }

    /// <summary>
    /// 标记「已自定义」——**只在值真的与推荐值不同时才标**。
    ///
    /// <para>为什么不无条件标：焦点进出输入框也会触发 LostFocus。
    /// 若照单全收，用户只是点进去看了一眼，<c>ExternalLogTouched</c> 就被置位，
    /// 之后换脚本再也不更新推荐值，而界面上还会显示"已自定义" —— 看起来像功能坏了。</para>
    /// </summary>
    private void MarkExternalLogTouched()
    {
        if (_suppressExternalLogEvents)
        {
            return;
        }

        var task = EditorTask;
        if (task is null || task.ExternalLogTouched)
        {
            return;
        }

        if (_argsLogPlan is not null && SameAsPlan(task, _argsLogPlan))
        {
            return;
        }

        task.ExternalLogTouched = true;
        RefreshProfileHints();
    }

    private static bool SameAsPlan(TaskConfig task, LaunchLogPlan plan) =>
        string.Equals((task.ExternalLogPath ?? string.Empty).Trim(), plan.Directory ?? string.Empty,
            StringComparison.OrdinalIgnoreCase)
        && string.Equals(ExternalLogDefaults.NormalizePattern(task.ExternalLogPattern), plan.Pattern,
            StringComparison.Ordinal)
        && string.Equals(ExternalLogEncodings.Normalize(task.ExternalLogEncoding), plan.Encoding,
            StringComparison.Ordinal)
        && task.ExternalLogFollowTail == plan.FollowTail
        && task.ExternalLogRecursive == plan.Recursive;

    /// <summary>状态行 + 两个按钮的可用性，全部由"识别结果 + 是否已自定义"推导。</summary>
    private void RefreshLogProfileHint()
    {
        var task = EditorTask;
        ApplyLogPresetButton.IsEnabled = false;
        RestoreLogPresetButton.Visibility = Visibility.Collapsed;

        if (task is null)
        {
            LogProfileHint.Text = "选完脚本路径后，这里会显示识别出的项目与推荐日志位置";
            return;
        }

        if (_argsLogPlan is null)
        {
            LogProfileHint.Text = "未收录这个脚本，日志位置请手动填写";
            return;
        }

        if (!_argsLogPlan.Enabled)
        {
            LogProfileHint.Text = $"该项目不落盘日志：{_argsLogPlan.Summary}";
            return;
        }

        var target = _argsLogPlan.HasDirectory
            ? DescribeLogTarget(task, _argsLogPlan)
            : "（未找到推荐目录，需手填）";

        if (_argsLogPlan.HasDirectory)
        {
            ApplyLogPresetButton.IsEnabled = true;
        }

        if (task.ExternalLogTouched)
        {
            LogProfileHint.Text = $"已自定义（推荐值：{target}）";
            RestoreLogPresetButton.Visibility = Visibility.Visible;
            return;
        }

        var name = string.IsNullOrWhiteSpace(_argsLogPlan.PresetName) ? string.Empty : $" · {_argsLogPlan.PresetName}";
        LogProfileHint.Text = $"{_argsLogPlan.Basis}{name}：{target}";
    }

    // ---------------- 进程清理登记 ----------------

    /// <summary>
    /// 焦点进入某个框时的值快照。**只有"值确实变了"才算用户手改** ——
    /// 光点进去又出来（Tab 划过、点一下看看）不该把自动填写锁死，否则用户
    /// 只是浏览一遍，预设就再也不填了，而界面上看不出发生过什么。
    /// </summary>
    private string _cleanupSnapshot = string.Empty;

    /// <summary>五个框（两个关键词 + 三栏）的联合指纹：它们回答的是同一件事 —— 停止时要清谁。</summary>
    private static string CleanupFingerprint(TaskConfig? task)
    {
        if (task is null)
        {
            return string.Empty;
        }

        return string.Join("\u0001",
            task.ProcessKeywordsText,
            task.WindowKeywordsText,
            task.LauncherProcess,
            task.MainProcess,
            task.GameProcess);
    }

    private void OnCleanupFieldGotFocus(object sender, RoutedEventArgs e)
        => _cleanupSnapshot = CleanupFingerprint(EditorTask);

    private void OnCleanupFieldLostFocus(object sender, RoutedEventArgs e)
    {
        var task = EditorTask;
        if (task is null)
        {
            return;
        }

        var current = CleanupFingerprint(task);
        if (string.Equals(current, _cleanupSnapshot, StringComparison.Ordinal))
        {
            return;
        }

        _cleanupSnapshot = current;
        task.CleanupTouched = true;
        RefreshCleanupHint();
    }

    /// <summary>
    /// 「按预设重填」：丢弃手改、回到预设值。
    ///
    /// <para>【为什么必须先清空再 Apply】`Apply` 的清理三栏是"只填空"的 ——
    /// 不清空的话，用户改过的值会让它一个都不写，按钮点了没反应。
    /// 关键词也一起清：它们与三栏共用 <see cref="TaskConfig.CleanupTouched"/>。</para>
    /// </summary>
    private void OnResetCleanupClick(object sender, RoutedEventArgs e)
    {
        var task = EditorTask;
        if (task is null)
        {
            return;
        }

        var match = LaunchPresetResolver.Match(_argsChoices, task.Args);
        var cleanup = match?.Cleanup;
        if (cleanup is null || !cleanup.IsUsable || ApplyRecommendedCheck.IsChecked != true)
        {
            // 没勾「同时套用推荐设置」时不清空：清了就再也填不回来，等于把用户的配置抹掉
            task.CleanupTouched = false;
            RefreshCleanupHint();
            return;
        }

        task.CleanupTouched = false;
        task.LauncherProcess = string.Empty;
        task.MainProcess = string.Empty;
        task.GameProcess = string.Empty;
        task.ProcessKeywords = new List<string>();
        task.WindowKeywords = new List<string>();

        ApplyChoice(match!);
    }

    /// <summary>
    /// 说明行：只如实说来源，不做"填错"判定（这里没有判定能力）。
    /// 「游戏进程为空」单独点出来 —— 那是"停止后游戏还在跑"最常见的原因。
    /// </summary>
    private void RefreshCleanupHint()
    {
        var task = EditorTask;
        CleanupResetButton.Visibility = Visibility.Collapsed;

        if (task is null)
        {
            CleanupHint.Text = "选完脚本后，这里会显示该项目建议登记的清理进程";
            return;
        }

        var hasGame = task.GameProcess.Trim().Length > 0;
        var gameTail = hasGame ? string.Empty : "；游戏进程为空，停止时不会清理游戏本体";

        if (task.CleanupTouched)
        {
            var cleanupOfTouched = CurrentCleanup();
            CleanupResetButton.Visibility =
                cleanupOfTouched is { IsUsable: true } && ApplyRecommendedCheck.IsChecked == true
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            CleanupHint.Text = $"已手动登记，不再随启动方式变化{gameTail}";
            return;
        }

        var cleanup = CurrentCleanup();
        if (cleanup is null || !cleanup.IsUsable)
        {
            // 没有预设建议时别再让用户自己想办法：直接告诉他"跑一次 + 点采集"。
            // 55 个项目里 46 个属于这种情况（本机没装那些游戏，无法预置名字）。
            var candidateCount = VM.CandidateProcessesFor(task.DisplayName).Count;
            CleanupHint.Text = candidateCount > 0
                ? $"上次运行记到 {candidateCount} 个新进程，可点「从上次运行填入」挑出游戏本体{gameTail}"
                : $"这个脚本没有清理登记建议：先跑一次任务，再用「从上次运行填入」采集游戏进程{gameTail}";
            return;
        }

        var basis = string.IsNullOrWhiteSpace(cleanup.Summary) ? cleanup.Source : cleanup.Summary;
        CleanupHint.Text = $"已按预设登记：{basis}{gameTail}";
    }

    /// <summary>
    /// 已知模拟器进程名。候选里出现时单独标注、默认不勾 ——
    /// 它们是多开共用的，按名清等于把所有实例一起关掉。
    /// </summary>
    private static readonly string[] SimulatorProcessNames =
    {
        "MuMuNxDevice", "MuMuPlayer", "HD-Player", "LdVBoxHeadless",
        "NemuPlayer", "MEmuHeadless", "BlueStacks", "dnplayer", "NoxVMHandle",
    };

    /// <summary>
    /// 「从上次运行填入」：把上次任务运行期间**新出现**的进程列出来，勾一下写进「游戏进程」。
    ///
    /// <para>【为什么是"勾选"而不是自动写】这一栏会被 <c>TerminateProcessKeyword</c> 按名全局匹配，
    /// 填错等于杀别人的程序。采集只能回答"它确实在这段时间冒出来了"，回答不了"它就是游戏"——
    /// 最后这一步必须由人确认。</para>
    /// </summary>
    private void OnFillCleanupFromRunClick(object sender, RoutedEventArgs e)
    {
        var task = EditorTask;
        if (task is null)
        {
            return;
        }

        var candidates = VM.CandidateProcessesFor(task.DisplayName);
        if (candidates.Count == 0)
        {
            CleanupHint.Text = "上次运行没有记录到新进程：本地任务要先跑一次；"
                + "远程通道还需要代理升级到带采集回传的版本并重新连上。";
            return;
        }

        var panel = new StackPanel { Spacing = 8, MinWidth = 300 };
        panel.Children.Add(new TextBlock
        {
            Text = "上次运行期间新出现的进程，勾选后写入「游戏进程」：",
            TextWrapping = TextWrapping.Wrap,
        });

        foreach (var candidate in candidates)
        {
            var bare = ProcessHelper.BareImageName(candidate.Name);
            var isSimulator = SimulatorProcessNames.Any(
                n => string.Equals(n, bare, StringComparison.OrdinalIgnoreCase));

            panel.Children.Add(new CheckBox
            {
                Content = isSimulator
                    ? $"{candidate.Name}（模拟器：会连带关掉里面的其他游戏）"
                    : candidate.Name,
                IsChecked = !isSimulator,
                Tag = candidate.Name,
            });
        }

        var apply = new Button
        {
            Content = "写入游戏进程",
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        panel.Children.Add(apply);

        var flyout = new Flyout { Content = panel };
        apply.Click += (_, _) =>
        {
            var picked = new List<string>();
            foreach (var child in panel.Children)
            {
                if (child is CheckBox { IsChecked: true, Tag: string name })
                {
                    picked.Add(name);
                }
            }

            if (picked.Count > 0)
            {
                task.GameProcess = MergeProcessNames(task.GameProcess, picked);
                // 这是用户主动写入的，与手打等价：置位后预设不再覆盖
                task.CleanupTouched = true;
                RefreshCleanupHint();
            }

            flyout.Hide();
        };

        flyout.ShowAt((FrameworkElement)sender);
    }

    /// <summary>把新名字并进已有的分号串（去重、保持原有顺序）。</summary>
    private static string MergeProcessNames(string existing, List<string> added)
    {
        var parts = new List<string>(KeywordHelper.Normalize(existing));
        foreach (var name in added)
        {
            var text = name.Trim();
            if (text.Length == 0)
            {
                continue;
            }

            if (!parts.Any(p => string.Equals(p, text, StringComparison.OrdinalIgnoreCase)))
            {
                parts.Add(text);
            }
        }

        return KeywordHelper.ToText(parts);
    }

    /// <summary>当前参数命中的那条预设所带的清理建议（手打参数时可能没有）。</summary>
    private LaunchCleanup? CurrentCleanup()
    {
        var task = EditorTask;
        if (task is null)
        {
            return null;
        }

        return LaunchPresetResolver.Match(_argsChoices, task.Args)?.Cleanup;
    }

    /// <summary>两个说明行一起刷（调用方原先只刷日志那行）。</summary>
    private void RefreshProfileHints()
    {
        RefreshCleanupHint();
        RefreshLogProfileHint();
    }

    /// <summary>
    /// 「目录 + 模式」的显示形态：能相对脚本目录就相对（<c>logs · 模式 log-YYYYMMDD.log</c>），
    /// 否则退回绝对路径。整条 <c>C:\Program Files\...</c> 会把这行挤爆。
    /// </summary>
    private static string DescribeLogTarget(TaskConfig task, LaunchLogPlan plan)
    {
        var directory = plan.Directory;
        try
        {
            var scriptPath = (task.ScriptPath ?? string.Empty).Trim();
            var exeDirectory = OneDragonInstallation.GetSourceRoot(scriptPath) ?? Path.GetDirectoryName(scriptPath);
            if (!string.IsNullOrEmpty(exeDirectory)
                && directory.StartsWith(exeDirectory, StringComparison.OrdinalIgnoreCase))
            {
                directory = directory.Substring(exeDirectory.Length).TrimStart('\\', '/');
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("task-edit.log-target-preview", error, level: FailureLog.Level.Warning);
        }

        return directory.Length == 0 ? plan.Pattern : $"{directory} · 模式 {plan.Pattern}";
    }

    /// <summary>
    /// 说明行 + 完整命令行。
    /// 命中判定**以 Args 的文本反查为准**（不用选中项：手写时压根没有选中项）。
    /// </summary>
    private void RefreshArgsHint()
    {
        var task = EditorTask;
        if (task is null)
        {
            ArgsHintText.Text = string.Empty;
            ArgsCommandText.Text = string.Empty;
            return;
        }

        var text = (task.Args ?? string.Empty).Trim();
        var match = LaunchPresetResolver.Match(_argsChoices, text);
        var parts = new List<string>();

        // ⚠️ 先判命中、后判空：有项目的主推方式就是"不带参数启动"（MaaEnd 依赖自己的设置项），
        //    这种情况空参数**也是**一条命中的预设，不能落到通用的"可留空"提示上，
        //    否则用户选完看不到那条方式的前置条件。
        if (match is not null)
        {
            if (match.Summary.Length > 0)
            {
                parts.Add(match.Summary);
            }

            if (match.Precondition.Length > 0)
            {
                parts.Add(match.Precondition);
            }

            if (match.Volatile)
            {
                parts.Add("参数里的序号随上游版本变化，建议先按界面任务顺序核对。");
            }

            if (!match.Verified)
            {
                parts.Add("该参数未在项目文档中确认。");
            }
        }
        else if (text == LaunchPresetResolver.LegacyMarch7thMainArgs
            && _argsChoices.Any(choice => choice.Key == "m7a:main" && choice.Args == LaunchPresetResolver.March7thMainExitArgs))
        {
            parts.Add("None 会保留游戏。要在完成后退出游戏，请重新选择「完整运行」。Shutdown 会关机。");
        }
        else if (text.Length == 0)
        {
            parts.Add("可留空：留空表示不带任何参数启动。");
        }
        else
        {
            parts.Add("未收录的参数，请确认拼写。");
            var nearest = LaunchPresetResolver.Nearest(_argsChoices, text);
            if (nearest is not null)
            {
                parts.Add($"最接近的已知参数：{nearest.Args}");
            }

            if (text.Contains('{'))
            {
                parts.Add("含 {…} 占位符，运行时会被原样传给程序，记得换成实际名字。");
            }
        }

        if (text.Length > 0 && !task.UseArgs)
        {
            parts.Add("注意：「启用命令 / 参数」是关闭状态，这些参数不会生效。");
        }

        // 候选为空时把「识别依据」补上 —— 那是用户唯一的线索来源。
        if (_argsChoices.Count == 0 && _argsBasis.Length > 0)
        {
            parts.Add(_argsBasis);
        }

        if (_argsManualHint.Length > 0)
        {
            parts.Add(_argsManualHint);
        }

        ArgsHintText.Text = string.Join(" ", parts);
        ArgsHintText.Foreground = text.Length > 0 && match is null
            ? ThemeBrush("SystemFillColorCautionBrush") ?? ArgsHintText.Foreground
            : ThemeBrush("TextFillColorSecondaryBrush") ?? ArgsHintText.Foreground;

        RefreshArgsCommand(task, text);
    }

    private void RefreshArgsCommand(TaskConfig task, string text)
    {
        var path = (task.ScriptPath ?? string.Empty).Trim();
        if (path.Length == 0 || !task.UseArgs)
        {
            ArgsCommandText.Text = task.UseArgs ? string.Empty : "（命令 / 参数未启用，只启动脚本本身）";
            return;
        }

        try
        {
            var (fileName, arguments) = CommandLine.BuildTaskCommand(path, task.UseArgs, text);
            var exe = Path.GetFileName(fileName);
            ArgsCommandText.Text = arguments.Length > 0
                ? $"完整命令：\"{exe}\" {arguments}"
                : $"完整命令：\"{exe}\"（无参数）";
        }
        catch (Exception error)
        {
            FailureLog.Write("task-edit.command-preview", error, level: FailureLog.Level.Warning);
            ArgsCommandText.Text = string.Empty;
        }
    }

    private static Brush? ThemeBrush(string key) =>
        Application.Current.Resources.TryGetValue(key, out var value) ? value as Brush : null;

    private async void OnBrowseScript(object sender, RoutedEventArgs e)
    {
        if (EditorTask is not { } task)
        {
            return;
        }

        var generation = _loadGeneration;
        if (!IsEditorTarget(task)) return;
        var path = await DialogHelper.PickOpenFileAsync(
            ("脚本文件", ".exe"),
            ("脚本文件", ".bat"),
            ("脚本文件", ".cmd"),
            ("脚本文件", ".py"),
            ("所有文件", "."));
        if (App.MainWindow is not { } window || !await DialogHelper.ToUiThreadAsync(window)) return;

        // 选文件期间用户可能切走、删掉或新建了任务：认准同一个对象再写，
        // 否则脚本路径与自动生成的任务名会落到相邻那一条上。
        if (string.IsNullOrEmpty(path) || !IsCurrentPage(generation) || !ReferenceEquals(EditorTask, task))
        {
            return;
        }

        task.ScriptPath = path;

        if (string.IsNullOrWhiteSpace(task.Name) || task.Name.StartsWith("新任务", StringComparison.Ordinal))
        {
            task.Name = Path.GetFileNameWithoutExtension(path);
        }

        // 选了新脚本 = 候选集可能整个换掉：重新识别、换 ItemsSource、回填文本，
        // 并在参数为空时预填主推项（"选完脚本就能跑"）。
        ReloadArgsForCurrentTask(autoFillPrimary: true);

    }

    private void OnEditorKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!e.Handled && e.Key == Windows.System.VirtualKey.Z &&
            Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
        {
            for (var node = e.OriginalSource as DependencyObject; node is not null; node = VisualTreeHelper.GetParent(node))
                if (node is TextBox or RichEditBox or PasswordBox) return; // Keep native text undo.
            e.Handled = UndoLibraryEdit();
            return;
        }
        if (e.Handled || _editingSubtaskParent is null || !Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Menu).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)) return;
        if (e.Key is not (Windows.System.VirtualKey.Up or Windows.System.VirtualKey.Down)) return;
        if (!CommitPendingFormEdits()) return;
        MoveEditingSubtask(e.Key == Windows.System.VirtualKey.Up ? -1 : 1);
        e.Handled = true;
    }
}
