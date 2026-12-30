// -*- coding: utf-8 -*-
using System.Threading;
using Microsoft.UI.Xaml;
using ConfigSaveCoordinator = Yomori.UseCases.Configuration.ConfigSaveCoordinator;
using ApplyTaskToggles = Yomori.UseCases.Editing.ApplyTaskToggles;
using Yomori.Services;
using Yomori.UseCases.Runs;

namespace Yomori;

public partial class App : Application
{
    public static MainWindow? MainWindow { get; private set; }
    public static YomoriMcpServer? McpServer { get; private set; }

    /// <summary>全局共享视图模型，必须在 UI 线程上创建（内部会捕获 DispatcherQueue）。</summary>
    public static ViewModels.MainViewModel ViewModel { get; private set; } = null!;

    internal static ViewModels.HomePageModel Home { get; private set; } = null!;
    internal static ViewModels.BooleanSettingsModel BooleanSettings { get; private set; } = null!;
    internal static UseCases.Configuration.MirrorCredentialCommands MirrorCredentials { get; } = new(
        () => !string.IsNullOrEmpty(MirrorChyanUpdate.ReadCdk()), MirrorChyanUpdate.SaveCdk, MirrorChyanUpdate.ClearCdk);
    internal static ViewModels.ILegacyTaskSession CreateLegacyTaskSession() => new ViewModels.MainViewModel.LegacyTaskPageSession(ViewModel);
    internal static ViewModels.ITaskPage TaskPage => ViewModel;
    internal static ViewModels.ITaskPersistenceProbe TaskProbe => ViewModel;
    internal static ViewModels.ISettingsPage Settings => ViewModel;
    internal static ViewModels.IChannelsPage Channels => ViewModel;
    internal static ViewModels.ICalendarPage Calendar => ViewModel;
    internal static ViewModels.ILogsPage Logs => ViewModel;
    internal static ViewModels.IStatsPage Stats => ViewModel;
    internal static ViewModels.IWizardPage Wizard => ViewModel;
    internal static ViewModels.INotificationDetails NotificationDetails => ViewModel;
    internal static ViewModels.IWindowShell Shell => ViewModel;
    internal static ViewModels.IRenderView Renderer => ViewModel;
    internal static ViewModels.ICaptureView Capture => ViewModel;
    internal static ViewModels.ISurfaceCell SurfaceCell => ViewModel;
    internal static ViewModels.IRdpChannelPage RemoteChannel => ViewModel;
    internal static ViewModels.IMultiViewPage MultiView => ViewModel;
    internal static bool IsInstaller(string path) => ViewModels.MainViewModel.IsInstaller(path);

    public App()
    {
        InitializeComponent();
        UnhandledException += OnUnhandledException;

        // 崩溃落盘必须在构造时就装：App 的构造是 XAML 启动之后第一批跑的代码，
        // 而崩在它之前的那些（导航、布局、绑定）就归 CrashLog 在 Main 里装的
        // AppDomain.UnhandledException 兜底 —— 两者互补，缺一个就有一段盲区。
        Services.CrashLog.Install();
    }

    /// <summary>
    /// 主控端的正常启动路径。
    ///
    /// <b>注意：这里不再处理 <c>--rdp-agent</c>。</b>
    /// 代理模式由 <see cref="Program"/> 在调 <c>Application.Start</c> <b>之前</b>就分流走
    /// Rust 会话代理 了 —— 那条路不加载 XAML 运行时，
    /// 空载常驻内存比走完整 WinUI 启动低几十 MB（每个目标账户一份、全天常驻）。
    /// 所以能走到 OnLaunched 的，一定是主控端。
    /// </summary>
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // 安装部署可能先生成 config.json，向导是否需要显示由独立的完成标记决定。
        var wizardState = new InitWizardState(System.IO.Path.Combine(AppPaths.BaseDir, "init-wizard.json"));
        var needsInitialization = wizardState.IsPending();
        var skydive = new UseCases.Skydive.CodexSessionCoordinator(new UseCases.Skydive.SkyMediaPort(
            WindowGpuCapture.ListAsync, WindowGpuCapture.OpenAsync, CodexAppServerClient.StartAsync,
            SkydiveBackend.OpenAsync, SkydiveLive.RunAsync));
        ViewModel = new ViewModels.MainViewModel(initializationCompleted: !needsInitialization, skydive: skydive);
        var configSaveCoordinator = new ConfigSaveCoordinator(ViewModel);
        var taskToggleApplier = new ApplyTaskToggles(ViewModel, configSaveCoordinator);
        ViewModel.AttachApplicationEditors(configSaveCoordinator, taskToggleApplier);
        RelativeMouseController.Instance.Attach(new RelativeMousePort(ViewModel.ChannelDisplayName,
            ViewModel.IsSurfaceInputLocked, ViewModel.TryGetAgentServer, (id, server) =>
                ViewModel.Config.Rdp.Channels.FirstOrDefault(c => c != null && string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)) is { } channel
                    ? ChannelControlTarget.Resolve(id, channel.User, Models.RdpTargets.IsLocal(channel.Host), server) : null,
            ViewModel.AppendLog));
        BooleanSettings = new(() => ViewModel.SettingsSnapshot, () => ViewModel.CalendarModeActive, ViewModel.SetSettingsBoolean);
        Home = new(ViewModel, BooleanSettings);
        MainWindow = new MainWindow(needsInitialization);
        // 主窗口必须先 Activate：HWND 在这里创建，下面的 UI 看门狗 / 诊断转储都依赖它。
        MainWindow.Activate();
        NotificationService.Initialize(MainWindow.DispatcherQueue);

        // 共用命令类的界面间接层（见 Helpers/UiBridge 的类注释）：
        // 主控端在这里挂真实现；代理进程不链接 App，保持默认空实现。
        Helpers.UiBridge.Post = static action =>
        {
            var queue = MainWindow?.DispatcherQueue;
            if (queue is null || queue.HasThreadAccess)
            {
                action();
                return;
            }

            // 队列已关闭（退出中）就丢弃：这时抛出去只会让退出过程再崩一次。
            if (!queue.TryEnqueue(() => action())) FailureLog.Write("app.ui-post-rejected", level: FailureLog.Level.Warning);
        };
        Helpers.UiBridge.Notify = static (title, body) => NotificationService.Show(title, body);

        ViewModel.Initialize();

        var owner = ViewModel;
        var queueHost = new McpRunPort(owner.Runs, () => owner.Config, () => owner.Tasks,
            () => ScriptTransferGate.BlocksStart, () => owner.SaveConfig(),
            issue => owner.LogCompatibilityRejection("mcp-start", issue),
            () => owner.PanelStatusText, () => owner.PanelCurrentTask, () => owner.PanelProgressText);
        var edits = new McpEditPort(() => owner.Config, () => owner.Tasks, () => owner.CanEditMcpConfiguration,
            owner.SaveMcpConfiguration, owner.RefreshMcpDisplayPreferences, owner.RefreshMcpAppearance,
            () => owner.ChannelRemovalBusy, owner.RemoveAssociatedChannel,
            (parent, next) => owner.TrySaveSubtasks(parent, next, fromMcp: true));
        var calendar = new McpCalendarPort(() => owner.CalendarPlans, () => owner.CalendarModeActive, owner.RefreshCalendarClock);
        var scripts = new McpScriptPort(() => owner.Config, () => owner.ScriptEditBlocker, owner.SaveScriptEdit, owner.SaveMcpConfiguration);
        var status = new McpStatusPort(summary => new(owner.IsRunning, owner.PanelHasAbnormal,
            summary ? "" : owner.PanelStatusText, summary ? "" : owner.PanelCurrentTask,
            summary ? "" : owner.PanelProgressText, summary ? "" : owner.PanelElapsedText,
            summary ? "" : owner.PanelAbnormalReason), count => owner.LogLines.TakeLast(count).ToList());
        var desktop = new McpDesktopPort(() => owner.RdpSettings, owner.FindExistingAgentServer,
            owner.MstscaxState, owner.GetSurfaceClient, owner.IsMstscaxInputLocked, owner.IsSurfaceInputLocked,
            owner.ConnectChannelFromMcpAsync, id => { owner.CloseMstscaxChannel(id); owner.DisposeSurface(id); },
            handler => owner.EmbedClientChanged += handler, handler => owner.EmbedClientChanged -= handler,
            owner.RefreshAutomationGates);
        var delegation = MainWindow.Delegation;
        var sky = new McpSkyPort(() => delegation.Enabled, delegation.ExecuteAsync);
        McpServer = new YomoriMcpServer(MainWindow.DispatcherQueue, owner.AppendLog,
            new McpTaskStart(queueHost), new McpQueue(queueHost, taskToggleApplier), edits, calendar, scripts, status, desktop, sky);
        McpServer.Start();

        // 配置读完之后才能拿到真正的「窗口背景」取值，所以背景在这里落一次
        // （MainWindow 构造时配置还是空的，那里只订阅了明暗变化）。
        MainWindow.ApplyBackdrop();

        // 单实例：用户又双击了一次 exe 时，第二个进程会把信号打到这条命名事件上。
        // 窗口若收在状态栏里，这里负责把它叫回前台（否则用户会以为程序没反应，再点几次）。
        SingleInstance.StartListener(MainWindow.DispatcherQueue, () => MainWindow?.RestoreFromTray());

        // UI 线程无响应看门狗：必须在窗口建好（拿得到 HWND）之后装。
        //
        // 为什么单独一个后台线程，而不是又一个 DispatcherQueueTimer：本应用原有的
        // 心跳轮询 / 黑屏看门狗 / 1Hz 刷新 / 呈现节拍器全部跑在 UI 线程上，
        // UI 线程一卡它们会一起静默失效 —— 卡死于是表现为「没有任何日志、不会自愈」。
        // 看门狗用自己的线程 + SendMessageTimeout(SMTO_ABORTIFHUNG) 探测，
        // 与目标的消息泵无关，目标卡死时它一定超时。详见 UiHangWatchdog 的类注释。
        Services.UiHangWatchdog.Install(Helpers.WindowHelper.GetHwnd(MainWindow));

        // 测试版构建（CI 预发布 / 本机自编译）默认开启本次运行的故障转储；正式版仍为手动 opt-in。
        // 看门狗只监视本窗口，自动开启失败只写 crash.log，不影响启动流程。
        Services.DiagnosticWatchdog.StartForCurrentRun(Helpers.WindowHelper.GetHwnd(MainWindow));

        // 通知注册一直是静默降级的，出问题时"没收到通知"和"发不出去"分不清。
        // 这里把状态直接写进运行日志（失败时附带原因与 HResult）。
        ViewModel.AppendLog(NotificationService.DescribeStatus());
        if (NotificationService.DisabledDetail.Length > 0)
        {
            Services.CrashLog.WriteNote(
                "系统通知注册失败：" + Environment.NewLine + NotificationService.DisabledDetail);
        }

        if (needsInitialization)
        {
            // 等主窗口与首页布局完成，再显示首次启动向导。
            if (!MainWindow.DispatcherQueue.TryEnqueue(
                Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
                {
                    try
                    {
                        ViewModel.AppendLog("[初始化向导] 首次启动，显示初始化弹窗。");
                        var dialog = new Views.InitWizardDialog(wizardState);
                        dialog.Completed += () => ViewModel.Navigate("home");
                        dialog.Start(ViewModel.Config);
                        // 提前退出会在 Closing 中关闭主窗口，向导返回后无需激活窗口。
                        await Helpers.DialogHelper.ShowAsync(dialog);
                    }
                    catch (Exception error)
                    {
                        FailureLog.Write("app.initialization-wizard", error, wizardState.DiagnosticId);
                        throw;
                    }
                }))
                FailureLog.Write("app.initialization-wizard-queue-rejected", correlation: wizardState.DiagnosticId);
        }
    }

    /// <summary>
    /// UI 线程的未处理异常。
    ///
    /// 这里<b>仍然标记 <c>e.Handled = true</c>（不掀进程）</b>：WinUI 3 下一个未捕获的
    /// UI 异常会直接终止进程，正在跑的任务、已建立的 RDP 会话、尚未落盘的配置全丢 ——
    /// 那些损失远大于"进程活着但可能有点 inconsistent"。
    ///
    /// 但代价就是<b>崩溃变成了沉默</b>：界面僵住、进程还在、不留任何痕迹。
    /// 所以补上两件事，让沉默变成可查：
    ///   ① 完整异常栈 + 崩前业务日志末尾写进 crash.log；
    ///   ② 首次异常弹一次通知（只弹一次，否则连着崩会把用户淹了）。
    /// </summary>
    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        Services.TelemetryService.RecordCrash("managed", e.Exception?.GetType().Name, e.Exception?.TargetSite?.Module.Name);
        try
        {
            Services.CrashLog.WriteManaged("UI 线程未处理异常（已标记 Handled，进程继续）", e.Exception);
        }
        catch (Exception error)
        {
            FailureLog.Write("app.ui-crash-record", error);
        }

        if (Interlocked.Exchange(ref _uiCrashNotified, 1) == 0)
        {
            var correlation = Guid.NewGuid().ToString("N")[..12];
            // 通知是"锦上添花"：崩在 OnLaunched 之前时它还没注册，Show 会返回 false。
            // 那时用户什么提示都收不到 —— 顺手把"为什么没弹出来"记进 crash.log，
            // 否则下次看到"用户说没收到提示"时无从判断是通知坏了还是本来就没发。
            try
            {
                var path = Services.CrashLog.CrashLogPath;
                if (!Services.NotificationService.Show(
                    "Yomori遇到问题",
                    "界面出现了一个未处理的错误，程序没有关闭。详情见 " + path, correlation))
                {
                    FailureLog.Write("app.ui-crash-notification-unconfirmed", correlation: correlation);
                    Services.CrashLog.WriteNote(
                        $"UI 崩溃提示提交未确认。诊断编号 {correlation}。" + Services.NotificationService.LastError);
                }
            }
            catch (Exception error)
            {
                FailureLog.Write("app.ui-crash-notification", error, correlation);
            }
        }
    }

    /// <summary>UI 崩溃通知只发一次（1 = 已发过）。</summary>
    private static int _uiCrashNotified;
}
