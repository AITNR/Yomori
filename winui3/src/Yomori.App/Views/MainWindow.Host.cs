using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;
using Yomori.ViewModels;
using Yomori.Views;

namespace Yomori;

public sealed partial class MainWindow
{
    private bool _placementRestored, _retryingHost, _checkingPending;
    private string? _displayedWallpaper;
    private WindowAppearance? _displayedAppearance;
    private bool? _displayedSidebar;
    private Task? _releaseWindow;
    private (Guid Epoch, string Batch)? _promptedShutdown;
    private (Guid Epoch, string Batch, bool Hidden)? _exitAfterBatch;

    internal void ActivateRun(string? run) => ReceiveWindowEvent(() =>
    {
        if (_exiting) return;
        RestoreFromTray();
        if (string.IsNullOrEmpty(run)) return;
        if (App.Session.Connected && Guid.TryParseExact(run, "N", out var batch) && batch != Guid.Empty)
            _ = App.PageModels.LocateRunAsync(batch);
        else App.PageModels.ShowMessage("未能定位该批次，请重新接入后查看运行记录。");
    });

    private void OnHostChanged()
    {
        if (_windowSubscriptionsClosed || _exiting || _closingHost) return;
        var session = App.Session;
        var view = session.Current;
        if (_stopPending && (!session.Connected || !HostShellProjection.SameRun(_stopBasis, view))) EndStop(null);
        if (session.Connected || view?.Position.Epoch != _rollbackEpoch) _rollbackEpoch = null;
        if (session.AutoExited && !session.HasPending && !session.HasDrafts && !TryGetTaskSettingsDraftPage(out _))
        {
            RequestExit();
            return;
        }
        if (_hiddenToTray && (!session.Connected || view?.TrayInstalled != true)) RestoreFromTray();
        if (session.Connected && view?.Profile?.Window is { } window)
        {
            if (!_placementRestored)
            {
                try { RestoreWindowPlacement(); }
                catch (Exception error) { FailureLog.Write("window.restore-placement", error); }
                _placementRestored = true;
            }
            if (_displayedSidebar != window.SidebarCollapsed)
            {
                _displayedSidebar = window.SidebarCollapsed;
                SetSideStatusCollapsed(window.SidebarCollapsed, persist: false);
            }
            var appearance = VM.CaptureAppearance();
            if (_displayedAppearance != appearance)
            {
                _displayedAppearance = appearance;
                ApplyBackdrop();
            }
            if (_displayedWallpaper != window.WallpaperPath)
            {
                _displayedWallpaper = window.WallpaperPath;
                _ = UpdateWindowWallpaperAsync(DispatcherQueue, window.WallpaperPath, persistSelection: false);
            }
        }
        if (session.Connected && view is { ShutdownBatch: { Length: > 0 } batch, ShutdownSeconds: > 0 } &&
            _promptedShutdown != (view.Position.Epoch, batch) && !_closeDialogOpen)
        {
            _promptedShutdown = (view.Position.Epoch, batch);
            _ = ShowShutdownPromptAsync(view);
        }
        if (_exitAfterBatch is { } waiting)
        {
            if (waiting.Hidden && (!_hiddenToTray || VM.WindowCloseAction != WindowConfig.CloseActionAuto) ||
                !session.Connected || view == null || view.Position.Epoch != waiting.Epoch ||
                view.Active != null && view.Active.Batch != waiting.Batch || view.Active == null && view.Latest?.Batch != waiting.Batch ||
                session.HasPending || session.HasDrafts)
            {
                _exitAfterBatch = null;
                App.PageModels.ShowMessage("后台或批次已变化，已取消等待退出。");
            }
            else if (HostShellProjection.Settled(view, waiting.Epoch, waiting.Batch))
            {
                _exitAfterBatch = null;
                ScheduleAutoExit(waiting.Hidden);
            }
        }
        RefreshSideStatus();
        UpdateHostStatus();
    }

    private void UpdateHostStatus()
    {
        if (_windowSubscriptionsClosed || _exiting || _closingHost) return;
        var session = App.Session;
        bool connected = session.Connected && session.Current != null;
        bool wizard = session.Current?.Profile?.Policy?.WizardPending == true;
        bool pending = session.HasPending;
        bool maintenance = session.Current?.Maintenance == true;
        bool waiting = _exitAfterBatch != null || _autoExitTimer != null;
        var message = App.PageModels.FrontendMessage;
        bool showStatus = !connected || wizard || pending || session.Current?.Maintenance == true ||
            session.Status != "已接入后台。";
        string status = session.Current?.Maintenance == true && connected ? "后台正在维护，暂时不能修改。" :
            wizard && connected ? "请完成首次引导。" : session.Status;
        HostStatusText.Text = !showStatus ? message : string.IsNullOrWhiteSpace(message) ? status : $"{status}　{message}";
        HostNotice.Visibility = waiting || showStatus || message.Length != 0 ? Visibility.Visible : Visibility.Collapsed;
        HostRetryButton.Visibility = !connected || wizard ? Visibility.Visible : Visibility.Collapsed;
        HostRetryButton.IsEnabled = !_retryingHost && !_reviewingRollback;
        HostCancelWaitButton.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
        HostCheckButton.Visibility = (session.PendingOperation != null || maintenance && !pending) && connected ? Visibility.Visible : Visibility.Collapsed;
        HostCheckButton.Content = maintenance && !pending ? "结束维护…" : "核对操作";
        HostCheckButton.IsEnabled = !_checkingPending;
        HostDismissButton.Visibility = message.Length != 0 ? Visibility.Visible : Visibility.Collapsed;
        HostConnectItem.Text = connected ? wizard ? "重新打开引导" : "已连接 · 刷新状态" : "重试接入";
        HostConnectItem.IsEnabled = !_retryingHost && !_reviewingRollback;
        HostQuitItem.IsEnabled = connected;
        HostPrepareRollbackItem.IsEnabled = connected && !pending && !session.HasDrafts && !maintenance && !waiting && session.Current?.Active == null;
        HostReviewRollbackButton.Visibility = CanReviewRollback && !waiting ? Visibility.Visible : Visibility.Collapsed;
        HostReviewRollbackButton.IsEnabled = !_reviewingRollback;
        ToolTipService.SetToolTip(HostMenuButton, connected ? "已连接 · 后台状态与退出选项" : session.Status);
        NavView.IsEnabled = connected && !wizard;
        HeaderSettingsButton.IsEnabled = connected;
        WindowShuffleWallpaperButton.IsEnabled = App.PageModels.ShellWritable;
        CurrentChannelButton.IsEnabled = connected;
    }

    private async void OnHostRetryClicked(object sender, RoutedEventArgs args)
    {
        if (_retryingHost || _reviewingRollback || _exiting || _closingHost) return;
        _rollbackEpoch = null;
        _retryingHost = true;
        App.PageModels.ShowMessage("");
        UpdateHostStatus();
        try
        {
            if (App.Session.Connected && App.Session.Current?.Profile?.Policy?.WizardPending == false)
                await App.Session.RefreshAsync();
            else await App.RetryConnectionAsync();
        }
        catch (Exception error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.window.retry.c5642f03", handledRoute: true);
            ShowHostFailure("window.retry", error, "接入未完成，请检查后台状态后重试。");
        }
        finally { _retryingHost = false; UpdateHostStatus(); }
    }
    private async void OnCheckPendingClicked(object sender, RoutedEventArgs args)
    {
        if (_checkingPending || _exiting) return;
        _checkingPending = true;
        UpdateHostStatus();
        try
        {
            if (App.Session.Current is not { } basis || !App.Session.Connected) return;
            if (basis.Maintenance && !App.Session.HasPending) await LeaveMaintenanceAsync(basis);
            else if (App.Session.PendingOperation is Guid op) await CheckInterruptedOperationAsync(basis, op);
        }
        catch (Exception error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.window.pending.fb9f3789", handledRoute: true);
            ShowHostFailure("window.pending", error, "原操作尚未核实，请勿重复提交。");
        }
        finally { _checkingPending = false; UpdateHostStatus(); }
    }
    private async Task CheckInterruptedOperationAsync(Snapshot basis, Guid op)
    {
        var epoch = basis.Position.Epoch;
        var record = await App.Session.QueryPendingAsync();
        if (_windowSubscriptionsClosed || !App.Session.Connected || record.Position.Epoch != epoch ||
            App.Session.Current?.Position.Epoch != epoch) return;
        if (record.Error is not { Code: "uncertain" } fault || fault.Stage == "process-observation" ||
            App.Session.Current.Unresolved != op || record.Run != null && record.Run.Operation != op)
        {
            App.PageModels.ShowMessage(record.Error?.Message ?? (App.Session.HasPending ? "操作仍待核对，未重复提交。" : "已核对原操作。"));
            return;
        }
        var input = fault.Stage == "input-recovery";
        var channelDetails = (record.Run?.Channels ?? []).Where(c => c.State == "uncertain" && c.Channel.Length > 0)
            .Select(c => $"{HostShellProjection.Name(basis, c.Channel)} · 命令 {c.CommandId ?? "未记录"} · {c.Reason ?? "结果未知"}");
        var details = new List<string> { $"操作 {op}", $"批次 {record.Run?.Batch ?? "未记录"}" };
        details.AddRange(channelDetails);
        details.Add(input ? "请先断开原画面，检查远端所有按键和鼠标按钮均已释放，并核实输入效果。请勿重发输入。" :
            "请核对原脚本、保存的数据和相关通道，确认原进程已退出。代理重新在线无法证明原任务已结束。");
        details.Add("无法确认时请取消。确认后仍保留未知结果，不会重试原操作。恢复调度需要另行结束维护。");
        var confirm = new ContentDialog
        {
            Title = input ? "核实远端输入" : "核实中断记录",
            Content = new ScrollViewer { MaxHeight = 360, Content = new TextBlock { Text = string.Join(Environment.NewLine, details),
                TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true } },
            PrimaryButtonText = input ? "已核实输入效果和按键释放" : "已核实且原进程已退出",
            CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
        };
        if (await DialogHelper.ShowAsync(confirm) != ContentDialogResult.Primary || _windowSubscriptionsClosed ||
            App.Session.Current?.Unresolved != op || App.Session.Current.Position.Epoch != epoch) return;
        var result = await App.Session.SendForEpochAsync(new("acknowledge-interruption", op, Target: record.Run?.Batch, Enabled: true), epoch);
        App.PageModels.ShowMessage(result.Error?.Message ?? "已记录人工核实，原操作结果仍未知。请核对剩余记录，再选择结束维护。");
    }

    private async Task LeaveMaintenanceAsync(Snapshot basis)
    {
        var confirm = new ContentDialog
        {
            Title = "结束维护？", Content = "后台将重新接受操作，并按已授权的计划调度。请确认没有进行中的维护或更新。",
            PrimaryButtonText = "结束维护", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
        };
        if (await DialogHelper.ShowAsync(confirm) != ContentDialogResult.Primary || _windowSubscriptionsClosed || App.Session.HasPending ||
            App.Session.Current is not { Maintenance: true } current || current.Position != basis.Position) return;
        var result = await App.Session.SendForEpochAsync(new("resume"), basis.Position.Epoch);
        App.PageModels.ShowMessage(result.Error?.Message ?? "已请求结束维护，请核对后台状态。");
    }
    private void OnDismissMessageClicked(object sender, RoutedEventArgs args) => App.PageModels.ShowMessage("");
    private async Task ShowShutdownPromptAsync(Snapshot basis)
    {
        try
        {
            RestoreFromTray();
            var dialog = new ShutdownCountdownDialog(basis.ShutdownSeconds) { XamlRoot = Content.XamlRoot };
            if (await DialogHelper.ShowAsync(dialog) == ContentDialogResult.Primary && !_windowSubscriptionsClosed)
                await App.PageModels.ShellCancelShutdownAsync(basis);
        }
        catch (Exception error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.window.shutdown-prompt.793b2ff5", handledRoute: true);
            ShowHostFailure("window.shutdown-prompt", error, "后台安排了关机，可通过顶栏取消。");
        }
    }
    private void ShowHostFailure(string operation, Exception error, string message)
    {
        FailureLog.Write(operation, error, localOnly: true);
        if (!_windowSubscriptionsClosed) App.PageModels.ShowMessage(message);
    }
}
