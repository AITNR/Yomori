using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;
using Yomori.Views;

namespace Yomori;

public sealed partial class MainWindow
{
    private enum ExitChoice { Policy, Hide, Interface, All, PrepareRollback }
    private bool _closingHost;
    private Guid? _rollbackEpoch;
    private bool _reviewingRollback;
    private bool CanReviewRollback => !_exiting && !_windowSubscriptionsClosed && !_closingHost && !_retryingHost &&
        _rollbackEpoch is { } epoch && !App.Session.AutoExited && !App.Session.Connected && !App.Session.HasPending && !App.Session.HasDrafts &&
        App.Session.Current is { Maintenance: true, Active: null, Unresolved: null, ShutdownBatch: null } stopped &&
        stopped.Package?.Phase is not ("checking" or "downloading" or "uncertain") && stopped.Position.Epoch == epoch;

    private void OnPrepareRollbackClicked(object sender, RoutedEventArgs args) => _ = HandleCloseRequestAsync(ExitChoice.PrepareRollback);
    private async void OnReviewRollbackClicked(object sender, RoutedEventArgs args)
    {
        if (!CanReviewRollback || _reviewingRollback || _closeDialogOpen) return;
        _reviewingRollback = true;
        UpdateHostStatus();
        try { await HostMigration.ReviewRollbackAsync(RootGrid.XamlRoot); }
        catch (Exception error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.window.review-rollback.166edf84", handledRoute: true);
            ShowHostFailure("window.review-rollback", error, "离线核对未完成，请检查原数据和后台状态。");
        }
        finally { _reviewingRollback = false; UpdateHostStatus(); }
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_exiting && _releaseWindow?.IsCompleted == true) return;
        args.Cancel = true;
        // Leave the native Closing callback before an immediate UI-only exit calls Close().
        QueueWindowEvent(() => _ = HandleCloseRequestAsync(ExitChoice.Policy));
    }
    private void OnHideWindowClicked(object sender, RoutedEventArgs args) => _ = HandleCloseRequestAsync(ExitChoice.Hide);
    private void OnExitWindowClicked(object sender, RoutedEventArgs args) => _ = HandleCloseRequestAsync(ExitChoice.Interface);
    private void OnExitAllClicked(object sender, RoutedEventArgs args) => _ = HandleCloseRequestAsync(ExitChoice.All);
    public void RequestExit() => RequestExit(null);
    internal void RequestExit(string? diagnosticCorrelation) => ReceiveWindowEvent(() => _ = HandleCloseRequestAsync(ExitChoice.Interface));

    private async Task<ExitChoice?> ChooseCloseAsync()
    {
        if (App.Session.Current == null) return ExitChoice.Interface;
        var outcome = CloseDecision.Decide(VM.WindowCloseAction, VM.IsRunning);
        if (outcome == CloseOutcome.ExitUi) return ExitChoice.Interface;
        if (outcome == CloseOutcome.Ask)
        {
            var dialog = new CloseConfirmDialog(() => VM.IsRunning, VM.DescribeRunningForClose());
            var result = await DialogHelper.ShowAsync(dialog);
            if (result == ContentDialogResult.None) return null;
            var clicked = result == ContentDialogResult.Secondary ? CloseOutcome.Exit : CloseOutcome.HideToTray;
            var persist = CloseDecision.PersistFor(clicked, dialog.RememberChoice, dialog.SmartMode);
            if (persist != null && !await VM.SaveCloseActionAsync(persist)) return null;
            outcome = dialog.SmartMode ? CloseDecision.Decide(WindowConfig.CloseActionAuto, VM.IsRunning) : clicked;
        }
        return outcome == CloseOutcome.HideToTray ? ExitChoice.Hide : ExitChoice.All;
    }

    private async Task HandleCloseRequestAsync(ExitChoice requested, Snapshot? settled = null)
    {
        if (_exiting || _closeDialogOpen || _reviewingRollback || _scriptSettingsTransitionActive || _windowSubscriptionsClosed) return;
        bool afterBatch = settled != null;
        _closeDialogOpen = true;
        try
        {
            App.Session.CancelPermissionReview();
            VM.StopSky();
            if (ContentFrame.Content is RdpMultiViewPage multiView) multiView.CloseCellFullScreens();
            var choice = requested == ExitChoice.Policy ? await ChooseCloseAsync() : requested;
            if (choice == null) return;
            if (choice == ExitChoice.Hide) { HideToTray(); return; }
            if (!afterBatch) CancelExitWait();
            if (afterBatch && (App.Session.HasDrafts || TryGetTaskSettingsDraftPage(out _)))
            {
                RestoreFromTray();
                App.PageModels.ShowMessage("检测到未保存的内容，已取消自动退出。");
                return;
            }
            if (!await TryLeaveScriptSettingsBeforeCloseAsync() || _windowSubscriptionsClosed) return;
            if (App.Session.HasDrafts || TryGetTaskSettingsDraftPage(out _))
            {
                RestoreFromTray();
                App.PageModels.ShowMessage("有尚未保存的内容，请先保存或放弃草稿再退出。");
                return;
            }
            if (_headerStarting || _stopPending && choice is ExitChoice.All or ExitChoice.PrepareRollback)
            {
                App.PageModels.ShowMessage("任务操作尚未确认，请等待后台回执。");
                return;
            }
            _placementSaveTimer.Stop();
            if (!_hiddenToTray && App.Session.Connected && !afterBatch && _placementRestored) PersistWindowPlacement();
            await VM.FlushWindowPreferencesAsync();
            if (_windowSubscriptionsClosed || App.Session.HasDrafts) return;
            if (choice is ExitChoice.All or ExitChoice.PrepareRollback)
            {
                var review = choice == ExitChoice.PrepareRollback;
                if (settled != null && (!SameShutdownTarget(settled, App.Session.Current) ||
                    App.Session.Current?.Latest?.Batch != settled.Latest?.Batch))
                    throw new InvalidOperationException("退出范围已变化，已取消等待退出。");
                if (!await ConfirmHostExitAsync(settled, review) || review) return;
            }
            else if (!App.Session.AutoExited && (App.Session.HasPending || requested == ExitChoice.Policy))
            {
                var dialog = new ContentDialog
                {
                    Title = "仅退出界面？", PrimaryButtonText = "仅退出界面", CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close,
                    Content = (App.Session.HasPending ? "有操作尚未核实，重新打开后请先核对。\n" : "") +
                        (App.Session.Connected ? "后台会继续执行任务和已授权的计划。重新打开 Yomori 可查看进度。" :
                            "当前无法确认后台状态。关闭界面不会停止后台任务。")
                };
                if (await DialogHelper.ShowAsync(dialog) != ContentDialogResult.Primary || App.Session.HasDrafts) return;
            }
            await ExitInterfaceAsync();
        }
        catch (Exception error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.window.close.c5de9271", handledRoute: true);
            if (_hiddenToTray) RestoreFromTray();
            ShowHostFailure("window.close", error, error is InvalidOperationException ? error.Message : "退出未获确认，请核对后台状态。");
        }
        finally
        {
            _closeDialogOpen = false;
            _closingHost = false;
            if (!_exiting && !_windowSubscriptionsClosed)
            {
                RootGrid.IsHitTestVisible = true;
                SyncOcclusionGate();
                if (!App.Session.AutoExited) OnHostChanged();
            }
        }
    }

    private async Task<bool> ConfirmHostExitAsync(Snapshot? settled, bool review)
    {
        var session = App.Session;
        if (!session.Connected || session.Current is not { } basis || basis.Maintenance || session.HasPending || basis.ShutdownBatch != null)
            throw new InvalidOperationException("后台未接入、正在维护或有待处理的操作。请先核对，或选择仅退出界面。");
        if (basis.Package?.Phase is "checking" or "downloading" or "uncertain")
            throw new InvalidOperationException("下载或更新尚未结束，请等待确认后再退出全部。");
        if (settled == null)
        {
            bool busy = basis.Active != null;
            if (review && (busy || _exitAfterBatch != null || _autoExitTimer != null))
                throw new InvalidOperationException("请先等任务结束并取消等待退出，再停止后台核对回退。");
            var dialog = new ContentDialog
            {
                Title = review ? "停止后台并核对回退？" : "退出全部？",
                Content = VM.DescribeRunningForClose() + (review ? "\n本窗口将保留。确认后台正常退出后，才能离线核对数据和生成回退候选。" : ""),
                PrimaryButtonText = review ? "停止后台" : busy ? "等待本批次结束" : "退出全部",
                SecondaryButtonText = busy ? "停止本批次并退出" : "", CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };
            var result = await DialogHelper.ShowAsync(dialog);
            if (result == ContentDialogResult.None) return false;
            if (!SameShutdownTarget(basis, session.Current) || !session.Connected || session.HasDrafts || session.HasPending)
                throw new InvalidOperationException("任务、配置或连接已变化，请重新核对退出范围。");
            if (basis.Active is { } active)
            {
                if (result == ContentDialogResult.Secondary && !await VM.StopAsync(basis)) return false;
                _exitAfterBatch = (basis.Position.Epoch, active.Batch, false);
                App.PageModels.ShowMessage("正在等待当前批次结算。点击取消等待可保留后台。");
                return false;
            }
        }
        if (basis.Active != null || session.HasDrafts || _windowSubscriptionsClosed) return false;
        if (settled != null && (!SameShutdownTarget(settled, basis) || settled.Latest?.Batch != basis.Latest?.Batch))
            throw new InvalidOperationException("确认的批次已经变化，未继续退出。");
        _closingHost = true;
        RootGrid.IsHitTestVisible = false;
        VM.StopSky();
        SetGraphicsSuspended(true);
        _rollbackEpoch = null;
        await session.ShutdownAsync();
        if (review)
        {
            if (session.Connected || session.Current is not { Maintenance: true } stopped ||
                stopped.Position.Epoch != basis.Position.Epoch || session.HasDrafts || session.HasPending)
                throw new InvalidOperationException("无法核实原后台退出状态，离线回退已阻止。");
            _rollbackEpoch = basis.Position.Epoch;
            App.PageModels.ShowMessage("后台已正常退出。请选择“离线核对与回退”检查原数据。重新接入将关闭回退入口。");
        }
        return true;
    }
    private static bool SameShutdownTarget(Snapshot basis, Snapshot? current) => current != null &&
        basis.Position.Epoch == current.Position.Epoch && basis.Active?.Batch == current.Active?.Batch &&
        basis.Revision == current.Revision && basis.Profile?.Version == current.Profile?.Version &&
        (basis.Surfaces ?? []).Select(s => s.Instance).Order().SequenceEqual((current.Surfaces ?? []).Select(s => s.Instance).Order());

    private void ScheduleAutoExit(bool hiddenOnly)
    {
        if (_autoExitTimer != null || _exiting || App.Session.Current is not { } basis) return;
        var timer = _autoExitTimer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(3);
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            if (_autoExitTimer != timer) return;
            _autoExitTimer = null;
            UpdateHostStatus();
            if (hiddenOnly && (!_hiddenToTray || VM.WindowCloseAction != WindowConfig.CloseActionAuto)) return;
            if (!SameShutdownTarget(basis, App.Session.Current) || !App.Session.Connected || VM.IsRunning ||
                App.Session.Current?.Latest?.Batch != basis.Latest?.Batch || App.Session.HasDrafts || App.Session.HasPending)
            {
                RestoreFromTray();
                App.PageModels.ShowMessage("退出范围已变化或存在未确认操作，已取消自动退出。");
                return;
            }
            _ = HandleCloseRequestAsync(ExitChoice.All, settled: basis);
        };
        timer.Start();
        UpdateHostStatus();
    }
    private void CancelExitWait()
    {
        _exitAfterBatch = null;
        _autoExitTimer?.Stop();
        _autoExitTimer = null;
        UpdateHostStatus();
    }
    private void OnCancelWaitClicked(object sender, RoutedEventArgs args)
    {
        CancelExitWait();
        App.PageModels.ShowMessage("已取消等待退出。已提交的停止请求仍由后台处理。");
    }

    private async Task ExitInterfaceAsync()
    {
        if (_exiting || _windowSubscriptionsClosed) return;
        _exiting = true;
        RootGrid.IsHitTestVisible = false;
        await ReleaseWindowAsync();
        if (!_windowSubscriptionsClosed)
        {
            try { Close(); }
            catch
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.forwarded.window.exit-interface.d917ff18", handledRoute: true);
                _exiting = false;
                throw;
            }
        }
    }
    private Task ReleaseWindowAsync() => _releaseWindow ??= ReleaseWindowCoreAsync();
    private async Task ReleaseWindowCoreAsync()
    {
        App.Session.Changed -= OnHostChanged;
        App.Session.CancelPermissionReview();
        var correlation = Guid.NewGuid().ToString("N")[..12];
        RunWindowCleanup("window.stop-sky", VM.StopSky, correlation);
        RunWindowCleanup("window.release-graphics-input", App.PageModels.SuspendGraphics, correlation);
        try { await App.PageModels.ReleaseGraphicsAsync().WaitAsync(TimeSpan.FromSeconds(14)); }
        catch (Exception error) { FailureLog.Write("window.release-graphics", error, localOnly: true); }
        try { await App.Session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(14)); }
        catch (Exception error) { FailureLog.Write("window.release-session", error, localOnly: true); }
    }
}
