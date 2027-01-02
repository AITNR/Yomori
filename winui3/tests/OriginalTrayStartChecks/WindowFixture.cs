using Yomori.Contracts;

namespace Yomori.Views
{
    internal sealed class DailyOrchestrationPage { public bool ExternalExecutionClean { get; set; } = true; }
    internal static class MstscaxCaptureView
    {
        internal static bool IsForeground(MainWindow window) => window.Foreground;
    }
}

namespace Yomori
{
    // Lightweight substitutes for the unlinked WinUI controls and Host transport.
    internal static class App
    {
        internal static MainWindow MainWindow { get; set; } = null!;
        internal static State Session { get; set; } = null!;
        internal static State PageModels => Session;
        internal sealed class State(Snapshot initial)
        {
            internal bool Connected { get; set; } = true;
            internal bool HasPending { get; set; }
            internal bool HasDrafts { get; set; }
            internal Snapshot Current { get; set; } = initial;
            internal Action? Refresh { get; set; }
            internal void ShowMessage(string message) { }
            internal async Task RefreshAsync(CancellationToken ct)
            {
                await Task.Yield();
                Refresh?.Invoke();
                ct.ThrowIfCancellationRequested();
            }
        }
    }

    public sealed partial class MainWindow
    {
        private bool _exiting, _windowSubscriptionsClosed, _closingHost, _closeDialogOpen, _reviewingRollback, _headerDrive;
        private bool _retryingHost, _checkingPending;
        private object? _releaseWindow, _exitAfterBatch, _autoExitTimer;
        private bool GraphicsHardPaused { get; set; }
        private bool CalendarRequestClean { get; set; } = true;
        private bool Draft { get; set; }
        internal bool Foreground { get; set; } = true;
        private readonly MainWindow _windowQueue;
        private bool HasThreadAccess { get; set; } = true;
        private MainWindow() => _windowQueue = this;
        private MainWindow ContentFrame => this;
        private object? Content { get; set; }
        private bool TryGetTaskSettingsDraftPage(out object? page) { page = null; return Draft; }
        private void RestoreFromTray() => Restores++;
        private int Restores, Prompts, Accepted;
        private (bool SkyBusy, bool CanStart) VM = (false, true);
        private Action? DuringCalendar, DuringDialog;
        private bool Confirm = true;

        // Model the existing header and shell's guard transitions. The production predicate
        // must survive both changes but reject a stale basis at each async boundary.
        private async Task StartTodayFromHeaderAsync(Func<bool> reviewCurrent)
        {
            CalendarRequestClean = false;
            await Task.Yield();
            DuringCalendar?.Invoke();
            if (!reviewCurrent()) return;
            VM.CanStart = false;
            await Task.Yield();
            if (!reviewCurrent()) return;
            Prompts++;
            await Task.Yield();
            DuringDialog?.Invoke();
            if (Confirm && reviewCurrent()) Accepted++;
        }

        internal static async Task CheckReviews(Guid epoch, Action<bool, string> check)
        {
            var policy = new WorkspacePolicy("none", false, null, false, "off", 1, DateTimeOffset.UnixEpoch,
                0, 0, false, false);
            var profile = new ProfileView("fixed", "system", true, false, false, [], Policy: policy);
            var initial = new Snapshot(new(epoch, 1), 3, false, new(1, false), [], [], null, null, 0, false,
                null, CanRunLocal: true, TodayKey: "day", Profile: profile);
            MainWindow New()
            {
                App.Session = new(initial);
                return App.MainWindow = new MainWindow();
            }
            async Task Verify(MainWindow w, int prompts, int accepted, string label)
            {
                if (w.PrepareTrayStartReview()) await w.ReviewTodayFromTrayAsync(epoch, CancellationToken.None);
                check(w.Prompts == prompts && w.Accepted == accepted, label);
            }
            var w = New();
            w.DuringDialog = () => App.Session.Current = initial with { Position = new(epoch, 2) };
            await Verify(w, 1, 1, "normal review survives busy controls and harmless events");
            check(w.Restores == 1, "one visible restore");
            w = New();
            w.Confirm = false;
            await Verify(w, 1, 0, "cancel");
            w = New();
            App.Session.Current = initial with { CanRunLocal = false, Profile = profile with { Policy = policy with { AgentEnabled = true } } };
            await Verify(w, 1, 1, "manual agent review");
            void ChangeHost() => App.Session.Current = initial with { Position = new(Guid.NewGuid(), 1) };
            w = New();
            App.Session.Refresh = ChangeHost;
            await Verify(w, 0, 0, "replacement during refresh");
            w = New();
            w.DuringCalendar = ChangeHost;
            await Verify(w, 0, 0, "replacement before preflight");
            foreach (Action invalidate in new Action[] {
                ChangeHost, () => App.Session.HasDrafts = true, () => App.Session.HasPending = true,
                () => App.Session.Connected = false, () => w.Draft = true, () => w.Foreground = false,
                () => w.GraphicsHardPaused = true, () => w._closingHost = true, () => w._headerDrive = true,
                () => w.Content = new Views.DailyOrchestrationPage { ExternalExecutionClean = false },
                () => App.Session.Current = initial with { Revision = 4 },
                () => App.Session.Current = initial with { Unresolved = Guid.NewGuid() },
                () => App.Session.Current = initial with { CanRunLocal = false },
                () => App.Session.Current = initial with { Profile = profile with { Policy = policy with { Pending = 1 } } } })
            {
                w = New();
                w.DuringDialog = invalidate;
                await Verify(w, 1, 0, "invalidation during confirmation");
            }
            foreach (Action reject in new Action[] {
                () => w._exiting = true, () => w._windowSubscriptionsClosed = true, () => w._closeDialogOpen = true,
                () => w._retryingHost = true, () => w._checkingPending = true,
                () => w._reviewingRollback = true, () => w._releaseWindow = new(), () => w._exitAfterBatch = new(),
                () => w._autoExitTimer = new(), () => w.HasThreadAccess = false })
            {
                w = New();
                reject();
                await Verify(w, 0, 0, "blocked restore");
                check(w.Restores == 0, "never cancel pending exit");
            }
        }
    }
}
