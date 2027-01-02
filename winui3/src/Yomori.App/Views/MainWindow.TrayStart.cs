using Yomori.Contracts;
using Yomori.ViewModels;
using Yomori.Views;

namespace Yomori;

public sealed partial class MainWindow
{
    private bool TrayReviewClosing => _exiting || _windowSubscriptionsClosed || _closingHost || _closeDialogOpen ||
        _reviewingRollback || _releaseWindow != null || _exitAfterBatch != null || _autoExitTimer != null;

    internal bool PrepareTrayStartReview()
    {
        // Restoring a hidden window normally cancels a pending exit. A review must never do that.
        if (!_windowQueue.HasThreadAccess || TrayReviewClosing) return false;
        if (_retryingHost || _checkingPending) return false;
        RestoreFromTray();
        if (CalendarRequestClean && !App.Session.HasDrafts && !App.Session.HasPending && !_headerDrive && !VM.SkyBusy)
            return true;
        App.PageModels.ShowMessage("请先处理草稿、未决操作或正在进行的任务，再核对今日安排。");
        return false;
    }

    private bool TrayReviewCurrent(Snapshot basis)
    {
        // During preflight the header owns _headerStarting and the shell owns _shellBusy.
        // CalendarRequestClean and CanStart are entry guards, not continuation predicates.
        var session = App.Session;
        return _windowQueue.HasThreadAccess && ReferenceEquals(this, App.MainWindow) && !TrayReviewClosing &&
            !_retryingHost && !_checkingPending &&
            !GraphicsHardPaused && MstscaxCaptureView.IsForeground(this) && !_headerDrive && !VM.SkyBusy &&
            !TryGetTaskSettingsDraftPage(out _) &&
            (ContentFrame.Content is not DailyOrchestrationPage planner || planner.ExternalExecutionClean) &&
            session.Connected && !session.HasPending && !session.HasDrafts &&
            session.Current is { Profile.Policy: { WizardPending: false, Pending: 0 } policy,
                AutoExitBatch: null, ShutdownBatch: null } current &&
            (current.CanRunLocal || policy.AgentEnabled) &&
            current.Package?.Phase is not ("checking" or "downloading" or "uncertain") &&
            current.Latest?.Operation == basis.Latest?.Operation && HostShellProjection.StillCurrent(basis, current);
    }

    internal async Task ReviewTodayFromTrayAsync(Guid epoch, CancellationToken ct)
    {
        if (App.Session.Current is not { } basis || basis.Position.Epoch != epoch || !TrayReviewCurrent(basis))
        {
            App.PageModels.ShowMessage("请在前台核对后台状态、运行授权和今日安排，未启动任务。");
            return;
        }
        await App.Session.RefreshAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (!TrayReviewCurrent(basis) || !CalendarRequestClean || !VM.CanStart)
        {
            App.PageModels.ShowMessage("窗口、草稿或后台状态已变化，请重新核对今日安排。");
            return;
        }
        await StartTodayFromHeaderAsync(reviewCurrent: () => TrayReviewCurrent(basis));
    }
}
