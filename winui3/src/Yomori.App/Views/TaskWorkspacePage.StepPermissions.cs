using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Helpers;
using Yomori.ViewModels;
using FailureLog = global::Yomori.Services.FailureLog;

namespace Yomori.Views;

public sealed partial class TaskWorkspacePage
{
    private void AddStepPermissions(StackPanel host)
    {
        var tile = Tile("参数与回放授权", Line(Glyph("\uE72E", 19), Stack(Label("参数与回放授权", bold: true),
            Label("选择已保存的队列和步骤，逐项核对或撤销", 12, true)), Glyph("\uE76C", 12)), ReviewStepAsync);
        host.Children.Add(tile);
    }

    private async Task ReviewStepAsync()
    {
        if (VM is not IStepPermissionPage permissions || !CanEditLibrary || _form.LibraryBusy || LibraryDraft ||
            Draft is not { IsScriptTask: true, IsLegacyMasTask: false } draft ||
            Selected is not { Archived: false, Task: { IsScriptTask: true, IsLegacyMasTask: false } } saved)
        {
            Inform("暂时无法核对授权", "请先保存任务和排期，选择未归档的脚本并等待后台就绪。", InfoBarSeverity.Warning);
            return;
        }
        var generation = _loadGeneration;
        var editor = _library;
        var calendar = _calendar;
        var selection = new StepSelection(saved.Id, saved.Version, editor.Document.Revision);
        using var leave = new CancellationTokenSource();
        ContentDialog? showing = null;
        bool OnPage() => !leave.IsCancellationRequested && IsLoaded && _loadGeneration == generation &&
            _ready && _page == LibraryTag && ReferenceEquals(_library, editor) && ReferenceEquals(Draft, draft) &&
            ReferenceEquals(_calendar, calendar) && ReferenceEquals(Selected, saved) && ReferenceEquals(VM, permissions) &&
            editor.SelectedId == selection.TaskId && saved.Version == selection.Version && !saved.Archived &&
            editor.Document.Revision == selection.Revision && calendar.Document.Revision == selection.Revision &&
            draft.IsScriptTask && !draft.IsLegacyMasTask && !LibraryDraft && !_savingLibrary && !_form.LibraryBusy;
        bool CanReview() => OnPage() && CanEditLibrary && VM.IsCurrentEditor(calendar);
        void OnLeave(object sender, RoutedEventArgs e)
        {
            leave.Cancel();
            if (showing?.IsLoaded == true) showing.Hide();
        }
        Unloaded += OnLeave;
        try
        {
            var result = await permissions.ReviewStepAsync(selection, ChooseAsync, ConfirmAsync, CanReview, leave.Token);
            if (!OnPage() || result == StepPermissionResult.Cancelled) return;
            var (title, detail, severity) = result switch
            {
                StepPermissionResult.Granted => ("已授权所选步骤", "授权仅适用于核对过的程序和队列。", InfoBarSeverity.Success),
                StepPermissionResult.Revoked => ("已撤销所选步骤的授权", "该队列中引用此步骤的安排已失去这项授权。", InfoBarSeverity.Success),
                StepPermissionResult.NoArguments => ("没有启用的参数", "请在启动设置或脚本子任务中填写并保存参数，再核对授权。", InfoBarSeverity.Informational),
                StepPermissionResult.NoQueues => ("没有引用该任务的队列", "请先把此任务加入编排并保存。", InfoBarSeverity.Informational),
                StepPermissionResult.Denied => ("暂时不能授权或撤销", "请检查后台的运行与回放权限、代理就绪状态、程序和配置文件。通道回放要求直接等待父程序退出且只启用一个回放步骤。", InfoBarSeverity.Warning),
                StepPermissionResult.Unknown => ("授权结果待核实", "请重新打开预览核对当前状态。不会自动重试。", InfoBarSeverity.Warning),
                _ => ("此次核对已失效", "任务、队列或连接已变化，或预览已过期。请重新读取并核对。", InfoBarSeverity.Warning)
            };
            Inform(title, detail, severity);
        }
        catch (Exception error)
        {
            // Do not forward exceptions from a permission review to the general task action log.
            if (OnPage() && error is not OperationCanceledException { CancellationToken.IsCancellationRequested: true })
                FailureLog.Write("tasks.review-step", code: error.HResult, localOnly: true, coalesce: true);
            if (IsLoaded && generation == _loadGeneration) Inform("未完成核对", "请重新读取任务并核实授权状态。", InfoBarSeverity.Warning);
        }
        finally { Unloaded -= OnLeave; }

        async Task<bool> AskStepAsync(ContentDialog dialog)
        {
            if (!CanReview()) return false;
            // A dialog can wait behind another window's prompt. Recheck on display and on editor invalidation.
            void DismissStale()
            {
                if (ReferenceEquals(showing, dialog) && dialog.IsLoaded && !CanReview()) dialog.Hide();
            }
            var dispatcher = DispatcherQueue;
            void Changed(object? sender, EventArgs e)
            {
                if (dispatcher.HasThreadAccess) DismissStale();
                else dispatcher.TryEnqueue(DismissStale);
            }
            dialog.CloseButtonText = "取消";
            dialog.DefaultButton = ContentDialogButton.Close;
            dialog.Loaded += (_, _) => { if (!CanReview()) dialog.Hide(); };
            showing = dialog;
            var source = VM;
            source.SessionsChanged += Changed;
            try { return await DialogHelper.ShowAsync(dialog) == ContentDialogResult.Primary && CanReview(); }
            finally
            {
                source.SessionsChanged -= Changed;
                showing = null;
            }
        }

        async Task<StepChoice?> ChooseAsync(StepQueue[] queues, StepOption[] steps)
        {
            var queue = new ComboBox { Header = "执行队列", PlaceholderText = "请选择队列", HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = queues.Select(q => $"{q.Label} · {q.Uses.Length} 处引用").ToArray(), SelectedIndex = -1 };
            var step = new ComboBox { Header = "核对项目", PlaceholderText = "请选择主任务参数或已启用的子任务", HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = steps.Select(s => s.Label).ToArray(), SelectedIndex = -1 };
            var dialog = new ContentDialog
            {
                Title = "参数与回放授权", Content = Stack(Note($"{saved.Task.DisplayName} · 版本 {selection.Version}"), queue, step,
                    Note("仅预览已保存的项目。查看预览不会授权或启动任务。")),
                PrimaryButtonText = "查看预览", IsPrimaryButtonEnabled = false
            };
            void Enable(object sender, SelectionChangedEventArgs e) =>
                dialog.IsPrimaryButtonEnabled = queue.SelectedIndex >= 0 && step.SelectedIndex >= 0;
            queue.SelectionChanged += Enable;
            step.SelectionChanged += Enable;
            if (!await AskStepAsync(dialog) || queue.SelectedIndex < 0 || step.SelectedIndex < 0) return null;
            return new(queues[queue.SelectedIndex], steps[step.SelectedIndex]);
        }

        async Task<bool> ConfirmAsync(StepChoice choice, StepPreview preview)
        {
            var queue = choice.Queue;
            var uses = queue.Uses.Select(u => $"{RuleName(u.Rule)} · 时段 {u.Slot}（{u.Time ?? "手动"}）· 第 {u.Position} 项{(u.Enabled ? "" : "（停用）")}");
            var panel = Stack(Note($"{saved.Task.DisplayName} · 版本 {selection.Version}\n{choice.Step.Label}"),
                Note($"队列　{queue.Label}\n程序　{preview.Program}"),
                Note(preview.Approved ? "当前已授权。本次操作将撤销授权。" : "当前未授权。"));
            panel.Spacing = 10;
            if (preview.ReplaySummary is { } replay)
            {
                panel.Children.Add(Note(replay));
                panel.Children.Add(Note("回放可能切换前台窗口。标注和模板会移动鼠标并点击，UIA 会直接操作控件。请在一分钟内核对目标、文件、步数和摘要。重新连接代理后需重新核对。"));
            }
            else panel.Children.Add(Note("后台参数与已保存的内容逐字一致。若尚未核对内容，请先取消，返回启动设置或脚本子任务中查看。切勿填写密码或令牌。"));
            panel.Children.Add(Note($"本队列共 {queue.Uses.Length} 处引用，同一任务的此项授权在这些安排中共享。定时任务也能使用，关闭界面后仍有效。修改任务或重启后台后需重新授权。"));
            panel.Children.Add(Note(string.Join(Environment.NewLine, uses)));
            return await AskStepAsync(new ContentDialog
            {
                Title = preview.ReplaySummary == null ? "核对启动参数授权" : "核对回放授权",
                Content = new ScrollViewer { Content = panel, MaxHeight = 420, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
                PrimaryButtonText = preview.Approved ? "撤销此项授权" : "授权此队列使用"
            });
        }

        static TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
    }
}
