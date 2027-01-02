using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Yomori.Contracts;
using Yomori.Helpers;
using Yomori.Services;
using Yomori.ViewModels;

namespace Yomori;

public partial class App : Application
{
    private readonly SingleInstance _instance;
    private readonly DesktopActivation _initial;
    private readonly CancellationTokenSource _closed = new();
    private readonly SemaphoreSlim _activationGate = new(1, 1);
    private readonly StartupWizard _wizard = new();
    private bool _startupQueued;
    private bool _ready;
    private bool _allowWizard;
    private DesktopActivation? _pendingLink;

    public static MainWindow? MainWindow { get; private set; }
    internal static HostSession Session { get; private set; } = null!;
    internal static HostPageModels PageModels { get; private set; } = null!;
    internal static HomePageModel Home { get; private set; } = null!;
    internal static BooleanSettingsModel BooleanSettings => PageModels.BooleanSettings;
    internal static HostMirrorCredentials MirrorCredentials => PageModels.MirrorCredentials;
    internal static ViewModels.ITaskPage TaskPage => PageModels;
    internal static ViewModels.ISettingsPage Settings => PageModels;
    internal static ViewModels.IChannelsPage Channels => PageModels;
    internal static ViewModels.ICalendarPage Calendar => PageModels;
    internal static ViewModels.ILogsPage Logs => PageModels;
    internal static ViewModels.IStatsPage Stats => PageModels;
    internal static ViewModels.IWizardPage Wizard => PageModels;
    internal static ViewModels.INotificationDetails NotificationDetails => PageModels;
    internal static ViewModels.IWindowShell Shell => PageModels;
    internal static ViewModels.IRenderView Renderer => PageModels;
    internal static ViewModels.ICaptureView Capture => PageModels;
    internal static ViewModels.ISurfaceCell SurfaceCell => PageModels;
    internal static ViewModels.IRdpChannelPage RemoteChannel => PageModels;
    internal static ViewModels.IMultiViewPage MultiView => PageModels;
    internal static bool IsInstaller(string path) => string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase);

    internal App(SingleInstance instance, DesktopActivation initial)
    {
        _instance = instance;
        _initial = initial;
        UnhandledException += OnUnhandledException;
        var queue = DispatcherQueue.GetForCurrentThread();
        UiBridge.Post = action =>
        {
            if (_closed.IsCancellationRequested) return;
            if (queue.HasThreadAccess) action();
            else if (!queue.TryEnqueue(() => { if (!_closed.IsCancellationRequested) action(); }))
                FailureLog.Write("frontend.dispatch-rejected", level: FailureLog.Level.Warning);
        };
        Session = new HostSession(Guid.Empty, queue);
        PageModels = new HostPageModels(Session);
        Home = new HomePageModel(PageModels, BooleanSettings);
        UiBridge.Notify = (title, body) => UiBridge.Post(() => PageModels.ShowMessage($"{title}　{body}"));
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var window = new MainWindow();
        MainWindow = window;
        if (window.Content is not FrameworkElement root) throw new InvalidOperationException("无法载入主窗口。");
        var queue = window.DispatcherQueue;
        window.Closed += OnClosed;
        _instance.StartListener(intent => !_closed.IsCancellationRequested &&
            queue.TryEnqueue(() => WakeWindow(intent)),
            error => FailureLog.Write("frontend.activation", code: error.HResult, localOnly: true));
        root.Loaded += OnLoaded;
        window.Activate();
        window.ApplyBackdrop();
        UiHangWatchdog.Install(WindowHelper.GetHwnd(window));
        if (root.IsLoaded) BeginStartup(root);
    }

    private void OnLoaded(object sender, RoutedEventArgs args) => BeginStartup((FrameworkElement)sender);

    private void BeginStartup(FrameworkElement root)
    {
        root.Loaded -= OnLoaded;
        if (_closed.IsCancellationRequested || _startupQueued) return;
        _startupQueued = true;
        if (!root.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, StartConnection))
            throw new InvalidOperationException("主窗口无法进入启动队列。");
    }

    private void StartConnection()
    {
        if (_closed.IsCancellationRequested) return;
        _ready = true;
        Session.Changed += OnSessionChanged;
        _ = ActivateAsync(_initial, first: true);
        if (_pendingLink is { } link)
        {
            _pendingLink = null;
            WakeWindow(link);
        }
    }

    private void WakeWindow(DesktopActivation intent)
    {
        if (_closed.IsCancellationRequested) return;
        if (!_ready)
        {
            // A second review cannot wait behind startup and open after a cancellation.
            if (intent != default && !intent.ReviewEpoch.HasValue) _pendingLink = intent;
            return;
        }
        if (!intent.ReviewEpoch.HasValue) MainWindow?.ActivateRun(null);
        if (intent != default) _ = ActivateAsync(intent);
    }

    internal static Task RetryConnectionAsync() => ((App)Current).ActivateAsync(default, retry: true);

    private async Task ActivateAsync(DesktopActivation intent, bool first = false, bool retry = false)
    {
        var expired = intent.ReviewEpoch.HasValue ? "后台已变化，请在当前窗口重新核对今日安排。" :
            "这条通知已过期或属于其他数据来源。请从当前窗口查看运行记录。";
        var ct = _closed.Token;
        try
        {
            // Repeated launches never start a second discovery or change an active binding.
            if (retry || intent.ReviewEpoch.HasValue)
            {
                if (!_activationGate.Wait(0)) return;
            }
            else await _activationGate.WaitAsync(ct);
            try
            {
                if (ct.IsCancellationRequested || MainWindow?.Content?.XamlRoot is not { } root) return;
                if (intent.ReviewEpoch.HasValue && (!intent.IsValid || !MainWindow.PrepareTrayStartReview())) return;
                if (intent.Legacy) PageModels.ShowMessage("旧快捷方式已合并到当前界面。");
                if (retry) PageModels.ShowMessage("");
                var resolved = false;
                if (Session.WorkspaceId == Guid.Empty && (first || retry || intent.Workspace.HasValue))
                {
                    var id = await HostMigration.ResolveAsync(root, intent.Workspace, ct);
                    ct.ThrowIfCancellationRequested();
                    if (id == null || id == Guid.Empty || (intent.Workspace.HasValue && id != intent.Workspace))
                    {
                        PageModels.ShowMessage(intent.Workspace.HasValue ? expired : "尚未确认数据来源。可重试接入或退出。");
                        return;
                    }
                    Session.Bind(id.Value);
                    resolved = true;
                }
                if (intent.Workspace is Guid requested && (requested != Session.WorkspaceId ||
                    (!resolved && !await HostMigration.MatchesAsync(requested, ct))))
                {
                    PageModels.ShowMessage(expired);
                    return;
                }
                // A compatibility notification or shortcut can restore the window, but it must
                // never prompt for first-run choices. Explicit retry is a new user action.
                var offerWizard = retry || (first && intent == default);
                if (offerWizard) _allowWizard = true;
                if ((first || retry || intent.Workspace.HasValue) && !Session.Connected)
                {
                    // Compatibility links only attach to an existing Host. An obsolete link must
                    // not create a database, start a scheduler, or grant execution rights.
                    await Session.StartAsync(allowLaunch: intent.Workspace == null, ct: ct);
                }
                ct.ThrowIfCancellationRequested();
                if (intent.ReviewEpoch is Guid reviewEpoch)
                {
                    if (Session.WorkspaceId != intent.Workspace || !Session.Connected ||
                        Session.Current?.Position.Epoch != reviewEpoch || MainWindow is not { } window)
                    {
                        PageModels.ShowMessage(expired);
                        return;
                    }
                    await window.ReviewTodayFromTrayAsync(reviewEpoch, ct);
                    return;
                }
                if (intent.Batch is Guid batch)
                {
                    var epoch = Session.Current?.Position.Epoch;
                    var run = batch.ToString("N");
                    var reply = await Session.QueryAsync(new Command("activity", Target: run), ct);
                    ct.ThrowIfCancellationRequested();
                    if (!Session.Connected || reply.Error != null || reply.Position.Epoch != epoch ||
                        Session.Current?.Position.Epoch != epoch || reply.Run?.Batch != run)
                    {
                        PageModels.ShowMessage(expired);
                        return;
                    }
                    MainWindow?.ActivateRun(run);
                }
                if (offerWizard) _ = OfferWizardAsync(retry);
            }
            finally { _activationGate.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.app.activate.8101ad58", handledRoute: true);
        }
        catch (Exception error)
        {
            FailureLog.Write("frontend.connect", code: error.HResult, localOnly: true);
            if (!ct.IsCancellationRequested)
                PageModels.ShowMessage(Session.WorkspaceId == Guid.Empty
                    ? "无法核对数据来源。请检查目录权限和程序组件后重试。"
                    : !Session.Connected ? Session.Status : "无法核对运行记录，请刷新后重试。");
        }
    }

    private void OnSessionChanged()
    {
        if (_allowWizard) _ = OfferWizardAsync(retry: false);
    }

    private async Task OfferWizardAsync(bool retry)
    {
        const string again = "首次引导尚未完成。请在后台状态菜单中选择「重新打开引导」。";
        if (_closed.IsCancellationRequested || !Session.Connected ||
            Session.Current is not { Profile.Policy.WizardPending: true } view) return;
        var epoch = view.Position.Epoch;
        bool StillPending() => !_closed.IsCancellationRequested && Session.Connected &&
            Session.Current is { Profile.Policy.WizardPending: true } current && current.Position.Epoch == epoch;
        try
        {
            var result = await _wizard.OfferAsync(epoch, retry, async complete =>
            {
                var dialog = new Views.InitWizardDialog();
                dialog.Completed += complete;
                // The dialog may wait behind another prompt or never become visible. No wizard
                // work starts until Opened, and the original Host must still be ready then.
                dialog.Opened += (_, _) =>
                {
                    try
                    {
                        if (StillPending()) dialog.Start();
                        else dialog.Hide();
                    }
                    catch (Exception error)
                    {
                        FailureLog.Write("frontend.wizard-start", code: error.HResult, localOnly: true);
                        dialog.Hide();
                    }
                };
                await DialogHelper.ShowAsync(dialog);
            });
            if (result == false && StillPending()) PageModels.ShowMessage(again);
            if (result == true && !_closed.IsCancellationRequested && Session.Current?.Position.Epoch == epoch)
                PageModels.Navigate("home");
        }
        catch (Exception error)
        {
            FailureLog.Write("frontend.wizard-show", code: error.HResult, localOnly: true);
            if (StillPending()) PageModels.ShowMessage(again);
        }
    }

    private async void OnClosed(object sender, WindowEventArgs args)
    {
        _closed.Cancel();
        Session.Changed -= OnSessionChanged;
        UiHangWatchdog.Stop();
        PageModels.DetachSession();
        MainWindow = null;
        try { await Session.DisposeAsync(); }
        catch (Exception error) { FailureLog.Write("frontend.close", code: error.HResult, localOnly: true); }
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        // A failed window construction must not leave an invisible owner accepting activations.
        FailureLog.Write("frontend.unhandled", code: e.Exception?.HResult, localOnly: true);
        if (!_ready || _closed.IsCancellationRequested) return;
        e.Handled = true;
        PageModels.ShowMessage("界面遇到错误，请重新打开界面并核对后台状态。");
    }
}
