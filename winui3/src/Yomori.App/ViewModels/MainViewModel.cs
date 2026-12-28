// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Yomori.Domain.Runs;
using Yomori.UseCases.Configuration;
using Yomori.UseCases.Editing;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;
using Yomori.Views;

namespace Yomori.ViewModels;

/// <summary>
/// 全局视图模型：配置、任务队列、运行状态、日志、统计。
/// 所有来自执行器线程的回调都会先切回 UI 线程再更新绑定属性。
/// </summary>
public enum ChannelRunAction { Start, Starting, Pause, Resume, Stopping }

public sealed partial class MainViewModel : ObservableObject, IConfigSaveHost, ITaskToggleHost
{
    private const int MaxLogLines = 4000;

    /// <summary>
    /// 点「开始执行」后等代理上线的最长时间（秒）。超时即判本轮失败。
    ///
    /// <para>为什么是 45 秒而不是配置里的 <c>connect_timeout_seconds</c>：那个值是等
    /// **远程桌面会话**建立的（要留给凭据、登录、桌面初始化），而这里等的是"会话里那个常驻代理
    /// 回连主控端口"。登录自启任务把它拉起来通常在几秒内，45 秒足够且不会让人干等。</para>
    /// </summary>
    private const int AgentOnlineTimeoutSeconds = 45;

    /// <summary>内嵌画面诊断行的标签。带它的行默认不进「运行日志」页（见 <see cref="ShouldShowLogLine"/>）。</summary>
    private const string EmbedLogTag = "[embed]";

    /// <summary>
    /// 内存探针行的标签（形如 <c>[memory] private_mb=393 working_set_mb=402 …</c>）。
    /// 和 <see cref="EmbedLogTag"/> 一样默认不进「运行日志」页 —— 它每几秒一行、
    /// 一屏全是数字，把"任务跑到哪一步"顶得看不见。要看同样去开发者模式。
    /// </summary>
    private const string MemoryLogTag = "[memory]";

    /// <summary>
    /// 同步等 UI 线程干完一件事的上限（<see cref="RunOnUiThreadSync"/>）。
    /// 取值理由：那里排的都是「改个状态 + 刷个界面」的短活，正常几十微秒到几毫秒；
    /// 给 5 秒是留足余量 —— 真等满 5 秒基本可以确定 UI 线程卡住了，而不是慢。
    /// </summary>
    private static readonly TimeSpan UiThreadSyncTimeout = TimeSpan.FromSeconds(5);

    private readonly ConfigManager _configManager;
    private readonly FileLogger _logger;
    private readonly RuntimeStatsManager _statsManager;
    private readonly AgentSessionManager _agentSessions;
    private readonly DispatcherQueue _dispatcher;
    private readonly UiDispatch _uiDispatch;

    /// <summary>
    /// 自动切回主控会话的闸门。字段初始化器即创建，因为它的构造没有副作用，
    /// 而 Options 页在 Initialize 之前就可能读到状态。
    /// </summary>
    private readonly ControllerSessionReturnCoordinator _controllerSessionReturn =
        new(new ControllerSessionReturnService());

    /// <summary>正在跑「多通道任务启动」的嵌套计数；&gt;0 时手动连接回调不另起切回意图。</summary>
    private int _channelRunDepth;

    /// <summary>
    /// UU 远程修复的延迟调度：连接/执行这类操作之后静置 18 秒再动手，
    /// 避免和正在建立的会话抢时序。规则见 <see cref="UuSessionFixScheduler"/>。
    /// </summary>
    private readonly UuSessionFixScheduler _uuFixScheduler;

    /// <summary>连接成功后延迟整理一次主进程的常驻工作集。</summary>
    private readonly WorkingSetTrimScheduler _workingSetTrimScheduler;

    private ScriptRunner? _runner;
    private Task? _runTask;
    private DispatcherQueueTimer? _memorySampleTimer;

    // ---------------- 自动保存（见《配置自动保存计划书》） ----------------

    /// <summary>去抖 / 防重入状态机。纯逻辑，计时器在 <see cref="_autoSaveTimer"/>。</summary>
    private readonly ConfigAutoSaver _autoSaver = new();

    /// <summary>
    /// 自动保存的延迟计时器。<b>必须挂字段</b> —— 局部变量建的
    /// <c>DispatcherQueueTimer</c> 会被 GC，<c>Tick</c> 永远不来且完全静默（本项目踩过）。
    /// </summary>
    private DispatcherQueueTimer? _autoSaveTimer;
    private bool _autoSaveScheduled;

    /// <summary>
    /// 自动保存已启用。启用之前（构造、加载、初始化）发生的改动一律不排保存：
    /// 那段流程里的赋值是程序自己做的规整（迁移、兜底），不是用户编辑。
    /// </summary>
    private volatile bool _autoSaveEnabled;

    /// <summary>正在执行落盘内核。期间到达的通知全部忽略（它们由落盘自己产生）。</summary>
    private bool _applyingConfig;

    /// <summary>P2 配置编辑协调器。App 在创建视图模型后组装，旧入口保留兼容转发。</summary>
    private ConfigSaveCoordinator? _configSaveCoordinator;

    /// <summary>P2 任务开关协调器。只承接任务启用开关，其他编辑入口仍走旧兼容方法。</summary>
    private ApplyTaskToggles? _taskToggleApplier;

    /// <summary>最近一次自动保存失败的信息：同一条只写一次日志，免得刷屏。</summary>
    private string _lastAutoSaveError = string.Empty;

    private bool _isRunning;
    private string _statusText = "空闲";
    private string _currentTaskName = "-";
    private string _elapsedText = "00:00";
    private string _progressText = "0 / 0";
    private TaskConfig? _selectedTask;

    private int _runTaskErrorCount;

    public MainViewModel(bool initializationCompleted)
    {
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _uiDispatch = new UiDispatch(() => _dispatcher.HasThreadAccess, action => _dispatcher.TryEnqueue(() => action()));
        _uuFixScheduler = new UuSessionFixScheduler(
            _dispatcher,
            AppendLog,
            () => RdpSettings.UuSessionFixEnabled,
            correlation => UuSessionFixService.ApplyAsync(CancellationToken.None, correlation));
        _workingSetTrimScheduler = new WorkingSetTrimScheduler(
            _dispatcher,
            AppendLog,
            () => Config.TrimWorkingSetOnIdle);
        _configManager = new ConfigManager(AppPaths.ConfigPath);
        _logger = new FileLogger(AppPaths.LogDir, bindLog: DiagnosticRun.BindLog);
        var modelLogger = _logger;
        TaskLogModel.DiagnosticLog = message => modelLogger.Log(message);
        _statsManager = new RuntimeStatsManager(AppPaths.StatsDir);
        _agentSessions = new AgentSessionManager(AppendLog);
        _agentSessions.TimelineArtifactsChanged += RefreshOpenStatsPage;

        // 把「代理此刻在线吗」接到会话层（P7）。TCP 迁移后代理不再写 status.json，
        // 静态的 RdpSessionService 只能读桥文件，必然把在线代理判成离线。
        // 这里注入实例判据，返回 null 表示"这个账户我没有对应通道，别替我下结论"。
        RdpSessionService.AgentOnlineProbe = user =>
        {
            var channel = FindChannelForUser(user);
            return channel is null ? null : _agentSessions.IsOnline(channel);
        };

        RdpSessionService.AgentLinkSummaryProbe = user =>
        {
            var channel = FindChannelForUser(user);
            if (channel is null) return string.Empty;

            var server = _agentSessions.TryGetServer(channel);
            if (server is null) return string.Empty;

            var impl = string.Equals(server.Implementation, "rust", StringComparison.OrdinalIgnoreCase)
                ? "Rust"
                : server.Implementation ?? string.Empty;
            var integrity = server.Integrity switch
            {
                "high" => "已提权",
                "medium" => "未提权",
                _ => string.Empty,
            };

            var parts = new[] { server.AgentVersion, impl, integrity }
                .Where(p => !string.IsNullOrWhiteSpace(p));
            return string.Join(" · ", parts);
        };

        // 代理被杀时判断"它当时在不在跑任务"（R14）。会话层记着最后收到的 phase，
        // 断开不清 —— 清掉的话就再也说不清残留脚本是怎么来的。
        RdpSessionService.AgentLastPhaseProbe = user => _agentSessions.LastPhaseOf(user);

        // 弹窗遮挡闸门：原生子窗口恒在 XAML 之上，对话框弹出前必须先把画面藏起来，
        // 否则设置页、确认框都会被画面压住（airspace 限制，内嵌形态一直如此）。
        MstscaxVisibilityGate.Suspended += SuspendAllMstscaxHosts;
        MstscaxVisibilityGate.Resumed += ResumeAllMstscaxHosts;

        Config = _configManager.LoadForStartup(initializationCompleted);
        try
        {
            if (!ScriptTaskIdentity.Migrate(Config.Tasks, [], null,
                () => { _configManager.Save(Config, Guid.NewGuid().ToString("N")); return true; }))
                FailureLog.Write("mcp.task-identity-conflict", level: FailureLog.Level.Warning);
        }
        catch (Exception error)
        {
            FailureLog.Write("mcp.task-identity-migration", error, level: FailureLog.Level.Warning, localOnly: true);
        }
        TaskLogModel.SetEnabled(Config.UseTaskLogModel, Config.UseTaskLogModelForErrors);

        // 开发者模式一改就要重排日志页（不然开关看着像没生效）
        Config.PropertyChanged += OnConfigPropertyChanged;

        Tasks = new ObservableCollection<TaskConfig>(Config.Tasks);

        // 日志与统计集合必须在 StartListeners 之前就位：StartListeners 内部遇到端口或
        // agent.key 权限问题会立即同步调用 AppendLog，若集合尚未创建会直接抛 NullReferenceException
        // 中断 MainViewModel 构造并导致后续 XAML 绑定空指针崩溃。
        _displayLogs = new(MaxLogLines, ShouldShowLogLine, static (line, level) => new LogLineView(line, level));

        // 通知中心：每次启动都从空列表开始（历史通知只对当时那一刻有意义，
        // 见 NotificationCenter.ResetOnStartup 的说明）。挂变更回调之后
        // 铃铛上的红点与"未读就摇"都由这里驱动。
        Notifications = new NotificationCenter();
        Notifications.ResetOnStartup();
        Notifications.Changed += (_, _) =>
        {
            OnPropertyChanged(nameof(NotifyDotVisibility));
            OnPropertyChanged(nameof(HasUnreadNotifications));
        };

        // TCP 监听必须在用户点「开始执行」之前开好：代理由目标账户登录拉起，
        // 主控后启动是常态，靠客户端重连补上；开跑闸门再按在线判据拦人。
        _agentSessions.StartListeners(Config.Rdp.Channels);
        if (Config.Rdp.Channels.Count == 0 && !string.IsNullOrWhiteSpace(Config.Rdp.TargetUser))
        {
            _agentSessions.StartListeners(new[] { ChannelFromSettings() });
        }

        InitializeCalendarClockState();
    }

    /// <summary>
    /// 由 <see cref="App"/> 组装本批应用层组件。保留惰性回退，避免旧的宿主或静态工具
    /// 在尚未完成组装时失去原有保存入口。
    /// </summary>
    internal void AttachApplicationEditors(ConfigSaveCoordinator saveCoordinator, ApplyTaskToggles taskToggleApplier)
    {
        _configSaveCoordinator = saveCoordinator ?? throw new ArgumentNullException(nameof(saveCoordinator));
        _taskToggleApplier = taskToggleApplier ?? throw new ArgumentNullException(nameof(taskToggleApplier));
    }

    private ConfigSaveCoordinator ConfigSaveCoordinator =>
        _configSaveCoordinator ??= new ConfigSaveCoordinator(this);

    private ApplyTaskToggles TaskToggleApplier =>
        _taskToggleApplier ??= new ApplyTaskToggles(this, ConfigSaveCoordinator);

    // ---------------- 通知中心（铃铛） ----------------

    /// <summary>通知中心。消息落盘在程序目录的 <c>notifications.json</c>。</summary>
    public NotificationCenter Notifications { get; }

    /// <summary>铃铛上那个红点：有未读时才显示。</summary>
    public Visibility NotifyDotVisibility =>
        Notifications.HasUnread ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>有没有未读（摇铃铛动画看这个）。</summary>
    public bool HasUnreadNotifications => Notifications.HasUnread;

    /// <summary>执行用户在通知详情或设置页明确点击的动作。</summary>
    public Task ExecuteNotificationActionAsync(AppNotification item)
    {
        Notifications.MarkRead(item);

        try
        {
            if (item.DownloadedFile is { Length: > 0 } downloadedFile)
            {
                if (!File.Exists(downloadedFile))
                {
                    FailureLog.Write("update.downloaded-file-unavailable", correlation: item.Id, level: FailureLog.Level.Warning);
                    item.DownloadedFile = string.Empty;
                    item.DownloadStatus = "下载文件已移除，可以重新下载。";
                }
                else if (IsInstaller(downloadedFile))
                {
                    StartInstallerAndExit(downloadedFile, item.Id);
                }
                else
                {
                    OpenDirectory(Path.GetDirectoryName(downloadedFile)!);
                }

                return Task.CompletedTask;
            }

            if (item.Update is { DownloadUrl.Length: > 0 } update)
            {
                return DownloadNotificationPackageAsync(item, update.DownloadUrl, UpdateNetworkSettings.FromConfig(Config));
            }

            if (!item.HasAction)
            {
                return Task.CompletedTask;
            }

            switch (item.ActionKind)
            {
                case AppNotificationActions.OpenUrl:
                    OpenNotificationPage(item, item.ActionTarget);
                    break;
                case AppNotificationActions.OpenPath:
                    OpenDirectory(item.ActionTarget);
                    break;
                case AppNotificationActions.Download:
                    return DownloadNotificationPackageAsync(item, item.ActionTarget, UpdateNetworkSettings.FromConfig(Config));
                case AppNotificationActions.Install:
                    StartInstallerAndExit(item.ActionTarget, item.Id);
                    break;
            }
        }
        catch (Exception ex)
        {
            FailureLog.Write("notification.execute-action", ex, item.Id,
                level: ex is Win32Exception { NativeErrorCode: 1223 } ? FailureLog.Level.Info : FailureLog.Level.Error);
            item.DownloadStatus = $"操作失败：{ex.Message}";
            AppendLog($"[通知] {item.DownloadStatus}");
        }

        return Task.CompletedTask;
    }

    public void OpenNotificationPage(AppNotification item, string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || !UpdateService.OpenUrl(uri.AbsoluteUri))
        {
            item.DownloadStatus = "无法打开发布页。";
            AppendLog($"[通知] 无法打开链接：{url}");
        }
    }

    public static bool IsInstaller(string path) =>
        string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase);

    public async Task ConfirmClearNotificationsAsync()
    {
        if (Notifications.Items.Count == 0)
        {
            return;
        }

        var result = await DialogHelper.ShowMessageAsync(
            "清空通知", "确定清空全部通知吗？", closeText: "取消", primaryText: "清空");
        if (result == ContentDialogResult.Primary)
        {
            await RunOnUiThreadAsync(Notifications.Clear);
        }
    }

    // ---------------- 启动时检查更新 ----------------

    /// <summary>
    /// 启动后延迟几秒再查：启动瞬间要抢磁盘和网络的东西已经够多了
    /// （配置、日志、画面、代理预检），错开这几秒用户完全感觉不到。
    /// </summary>
    private const int StartupUpdateCheckDelaySeconds = 6;

    /// <summary>安装包下载到哪：程序目录下的 <c>updates</c>（管理员可写，用户也好找）。</summary>
    public static string UpdateDownloadDir => Path.Combine(AppPaths.BaseDir, "updates");

    /// <summary>是否已有一次下载在跑（并发写同一个 *.part 会把文件搞坏）。</summary>
    private int _updateDownloadBusy;

    /// <summary>
    /// 启动时按设置检查一次更新（取值见 <see cref="UpdateCheckModes"/>）。
    ///
    /// <para>整段在后台跑，**不阻塞启动**，结论通过通知中心（铃铛）呈现。
    /// 没更新 / 查不到 / 本机比远端新，一律不打扰 —— 启动时弹"检查更新失败"只会变成噪声，
    /// 那些情况只写运行日志。</para>
    /// </summary>
    public void BeginStartupUpdateCheck()
    {
        var mode = UpdateCheckModes.Normalize(Config.UpdateCheckMode);
        if (mode == UpdateCheckModes.Off)
        {
            AppendLog("[更新检查] 启动检查已在设置里关闭，跳过。");
            return;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(StartupUpdateCheckDelaySeconds)).ConfigureAwait(false);
            await RunStartupUpdateCheckAsync(mode).ConfigureAwait(false);
        });
    }

    private async Task RunStartupUpdateCheckAsync(string mode)
    {
        var channel = UpdateChannels.Normalize(Config.UpdateChannel);
        var network = UpdateNetworkSettings.FromConfig(Config);

        var result = await UpdateService.CheckAsync(channel, network).ConfigureAwait(false);
        AppendLog(result.LogLine);

        // 诊断行：不管结论是什么，先记下发布说明抓没抓到、摘要出几行。
        // 「通知里没有更新内容」这种反馈，只看着上面那行结论分不清是 body 没到手
        // 还是摘要规则没命中 —— 多这一行就能一眼判定（2026-10-29 为此查过一轮）。
        if (result.Latest is { } latest)
        {
            AppendLog($"[更新检查] 发布说明 {latest.Body.Length} 字符，摘要 {UpdateNotes.Summarize(latest.Body).Count} 行。");
        }

        if (result.Status != UpdateCheckStatus.UpdateAvailable || result.Latest is null)
        {
            return;
        }

        var release = result.Latest;
        AppNotification? item = null;
        await RunOnUiThreadAsync(() => item = PublishUpdateNotification(release, channel)).ConfigureAwait(false);
        if (mode == UpdateCheckModes.Download && item?.Update is { DownloadUrl.Length: > 0 } update)
        {
            await DownloadNotificationPackageAsync(item, update.DownloadUrl, network).ConfigureAwait(false);
        }
    }

    /// <summary>启动和手动检查的结果都在 UI 线程汇入通知中心。</summary>
    public AppNotification PublishUpdateNotification(GitHubRelease release, string channel)
    {
        var update = new UpdateNotificationDetails(
            UpdateService.CurrentVersion,
            release.Version,
            UpdateChannels.Normalize(channel),
            release.PublishedAt,
            release.Body,
            release.PageUrl,
            UpdateService.PickDownload(release)?.Url ?? string.Empty);
        var body = UpdateNotes.BuildBody(
            update.CurrentVersion,
            update.Version,
            UpdateChannels.Label(update.Channel),
            update.PublishedAt,
            update.Notes);
        return Notifications.UpsertUpdate(body, update);
    }

    /// <summary>下载的进度和结果跟随原通知。同一时刻只允许一次下载。</summary>
    private async Task DownloadNotificationPackageAsync(AppNotification item, string url, UpdateNetworkSettings network)
    {
        if (Interlocked.CompareExchange(ref _updateDownloadBusy, 1, 0) != 0)
        {
            FailureLog.Write("update.download-already-running", correlation: item.Id, level: FailureLog.Level.Info);
            Post(() =>
            {
                if (!item.HasProgress)
                {
                    item.DownloadStatus = "另一项更新正在下载，请稍后再试。";
                }
            }, item.Id);
            return;
        }

        var fileName = string.Empty;
        var target = string.Empty;
        var ok = false;
        string message;
        var stage = "update.resolve-download-target";

        try
        {
            fileName = UpdateService.FileNameFromUrl(url);
            target = Path.Combine(UpdateDownloadDir, fileName);
            stage = "update.begin-download-ui";
            await RunOnUiThreadAsync(() =>
            {
                item.DownloadStatus = "正在连接…";
                item.Progress = AppNotification.IndeterminateProgress;
            }, item.Id).ConfigureAwait(false);

            stage = "update.notification-download";
            AppendLog($"[更新检查] 开始下载 {fileName}（代理：{UpdateProxyModes.Label(network.ProxyMode)}）。");
            (ok, message) = await DownloadFromUpdateSourceAsync(url, fileName, target, network, item)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            FailureLog.Write(stage, ex, item.Id);
            message = ex.Message;
        }
        try { AppendLog($"[更新检查] {message}"); }
        catch (Exception error) { FailureLog.Write("update.download-result-log", error, item.Id); }

        void CompleteDownload()
        {
            try
            {
                if (ok) item.DownloadedFile = target;
                item.DownloadStatus = ok ? $"已下载 {fileName}" : $"下载失败：{message}";
                item.Progress = AppNotification.NoProgress;
                Notifications.MarkUnread(item);
            }
            finally
            {
                Interlocked.Exchange(ref _updateDownloadBusy, 0);
            }
        }

        if (!EnqueueUi(CompleteDownload, item.Id, "publish-update-download"))
        {
            FailureLog.Write("update.download-result-dispatch-rejected", correlation: item.Id, code: ok ? 1 : 0);
            Interlocked.Exchange(ref _updateDownloadBusy, 0);
        }
    }

    private async Task<(bool Ok, string Message)> DownloadFromUpdateSourceAsync(
        string githubUrl, string fileName, string targetPath, UpdateNetworkSettings network, AppNotification item)
    {
        async Task<(bool Ok, string Message)> DownloadAttemptAsync(
            string url, string status, CancellationToken cancellationToken = default, string? sha256 = null)
        {
            await RunOnUiThreadAsync(() =>
            {
                item.DownloadStatus = status;
                item.Progress = AppNotification.IndeterminateProgress;
            }, item.Id).ConfigureAwait(false);

            using var progressLifetime = new CancellationTokenSource();
            try
            {
                var progress = CreateDownloadProgress(item, progressLifetime.Token);
                return await UpdateService.DownloadAsync(url, targetPath, network, progress, cancellationToken,
                    expectedSha256: sha256, correlation: item.Id, readIdleTimeout: TimeSpan.FromSeconds(45)).ConfigureAwait(false);
            }
            finally
            {
                progressLifetime.Cancel();
            }
        }

        if (MirrorChyanUpdate.MatchInstaller(githubUrl, fileName) is { } installer
            && MirrorChyanUpdate.ReadCdk() is { Length: > 0 } cdk)
        {
            var (mirror, error) = await MirrorChyanUpdate.QueryAsync(network, installer.Channel, cdk,
                correlation: item.Id).ConfigureAwait(false);
            if (mirror is { Url: { } url, Sha256: { } sha256 } && mirror.Version == installer.Version)
            {
                using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                var result = await DownloadAttemptAsync(url, "正在连接 Mirror 酱…", budget.Token, sha256)
                    .ConfigureAwait(false);
                if (result.Ok)
                {
                    return (true, $"已通过 Mirror 酱下载并校验 {fileName}");
                }

                if (budget.IsCancellationRequested)
                    FailureLog.Write("update.mirror-download-budget-expired", correlation: item.Id, level: FailureLog.Level.Warning);
                error = result.Message;
            }
            else
            {
                FailureLog.Write("update.mirror-installer-unavailable", correlation: item.Id, level: FailureLog.Level.Warning);
            }
            error ??= "Mirror 酱当前提供的安装包与所选更新版本不一致。";
            var warning = error + " 已改用 GitHub 下载。";
            FailureLog.Write("update.installer-fallback-github", correlation: item.Id, level: FailureLog.Level.Warning);
            AppendLog($"[更新检查] {warning}");
            Post(() => Notifications.Add("Mirror 酱下载回退", warning, AppNotificationKinds.Warning), item.Id);
        }

        return await DownloadAttemptAsync(githubUrl, "正在连接 GitHub…").ConfigureAwait(false);
    }

    /// <summary>
    /// 下载进度的上报器：只在**整数百分比变化**时刷新那条通知。
    ///
    /// <para>为什么要节流：<see cref="UpdateService.DownloadAsync"/> 每读一块（80KB）就报一次，
    /// 一个 90MB 的安装包是一千多次回调。每次都往 UI 线程排队，会把消息泵塞满、
    /// 界面反而更卡（而且人眼也读不出 37.4% 和 37.6% 的差别）。</para>
    ///
    /// <para>为什么回 UI 线程：<c>Progress</c> / <c>DownloadStatus</c> 都绑定到界面，
    /// 后台线程直接赋值就是跨线程改绑定（<c>0x8001010E</c>）。</para>
    ///
    /// <para>进度只进不退：<see cref="Progress{T}"/> 的回调是排队的，
    /// 排在前面的旧百分比后执行时不该把进度条往回拖。</para>
    /// </summary>
    private IProgress<double> CreateDownloadProgress(AppNotification item, CancellationToken lifetime)
    {
        var gate = new object();
        var lastPercent = -1;

        return new Progress<double>(fraction =>
        {
            var percent = (int)Math.Round(Math.Clamp(fraction, 0d, 1d) * 100);

            lock (gate)
            {
                if (percent <= lastPercent)
                {
                    return;
                }

                lastPercent = percent;
            }

            Post(() =>
            {
                if (lifetime.IsCancellationRequested || percent <= item.Progress)
                {
                    return;
                }

                item.Progress = percent;
                item.DownloadStatus = $"正在下载 {percent}%";
            }, item.Id);
        });
    }

    private void StartInstallerAndExit(string setupPath, string correlation)
    {
        var stage = "update.installer-validate";
        try
        {
            if (!IsInstaller(setupPath) || File.GetAttributes(setupPath).HasFlag(FileAttributes.Directory))
                throw new InvalidDataException("找不到可运行的安装包，请重新下载安装包。");

            stage = "update.installer-main-window-unavailable";
            var window = App.MainWindow ?? throw new InvalidOperationException("主窗口未就绪，请稍后再运行安装程序。");
            stage = "update.installer-start";
            using var installer = Process.Start(new ProcessStartInfo(setupPath) { UseShellExecute = true })
                ?? throw new InvalidOperationException("Windows 未返回安装程序进程，Yomori 将保持运行。");
            FailureLog.Write("update.installer-started", correlation: correlation, code: installer.Id, level: FailureLog.Level.Info);
            UpdatePackageCleanup.MarkPendingDeletion(UpdateDownloadDir, setupPath, correlation);

            try { AppendLog("[更新检查] 安装程序已启动，本程序退出以便覆盖文件。"); }
            catch (Exception error) { FailureLog.Write("update.installer-status-log", error, correlation); }

            stage = "update.installer-request-exit";
            window.RequestExit(correlation);
        }
        catch (Exception error)
        {
            FailureLog.Write(stage, error, correlation,
                level: error is Win32Exception { NativeErrorCode: 1223 } ? FailureLog.Level.Info : FailureLog.Level.Error);
            throw;
        }
    }

    /// <summary>
    /// 清掉「已经装完」的安装包与超期残留。
    ///
    /// <para>为什么必然只能放在启动时做：点「安装」那一刻，安装器正拿着那个 exe 在跑，
    /// 文件被占用；本程序随即退出，没有机会再删。安装器启动后登记，留到下次启动处理。
    /// 记账与清单格式见 <see cref="UpdatePackageCleanup"/>。</para>
    ///
    /// <para>失败一律只写日志：清理是多占几十 MB 的问题，不能影响启动。</para>
    /// </summary>
    private void CleanupUpdatePackagesQuietly()
    {
        try
        {
            var directory = UpdateDownloadDir;
            var (deleted, remaining) = UpdatePackageCleanup.RunPendingCleanup(directory);
            var stale = UpdatePackageCleanup.SweepStale(directory);

            if (deleted + remaining + stale == 0)
            {
                return;
            }

            AppendLog(remaining == 0
                ? $"[更新检查] 已清理 {deleted} 个安装好的安装包、{stale} 个超期残留。"
                : $"[更新检查] 已清理 {deleted + stale} 个安装包，还有 {remaining} 个删不掉（被占用，下次启动再试）。");
        }
        catch (Exception ex)
        {
            FailureLog.Write("update.cleanup-on-startup", ex);
            AppendLog($"[更新检查] 清理安装包失败：{ex.Message}");
        }
    }

    private void LogMemorySample()
    {
        EmbedConnection[] connections;
        try { connections = _embeds.Values.ToArray(); }
        catch (Exception ex)
        {
            FailureLog.Write("memory.enumerate-connections", ex);
            return;
        }
        try
        {
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            // 归因字段（2026-11-03）：把「托管帧缓冲 / 整帧拷贝 / D3D 固定资源」与 Private Bytes
            // 放在同一行，才能判断上涨究竟跟着哪一项走，而不是一律归给 FreeRDP。
            AppendLog($"[memory] pid={process.Id} private_mib={process.PrivateMemorySize64 / 1048576} working_set_mib={process.WorkingSet64 / 1048576} " +
                $"threads={process.Threads.Count} handles={process.HandleCount} managed_mib={GC.GetTotalMemory(false) / 1048576} " +
                $"renderers={RdpD3DRenderer.LiveRenderers} clients={connections.Count(c => c.Client is not null)} " +
                $"task_workers={ScriptRunner.LiveTaskWorkers} log_workers={ScriptRunner.LiveLogWorkers} " +
                $"soft_states={Yomori.Views.RdpView.LiveSoftRenderStates} soft_in_flight={Yomori.Views.RdpView.SoftRendersInFlight} " +
                $"{RdpD3DRenderer.ResourceSummary()} {RdpEmbeddedClient.FrameCopySummary()}");
        }
        catch (Exception ex) { FailureLog.Write("memory.sample-controller", ex); }

        foreach (var connection in connections)
        {
            if (connection.Client is not { } client) continue;
            try { AppendSurfaceLog(connection.Key, "[memory] " + client.Diag()); }
            catch (Exception ex)
            {
                FailureLog.Write("memory.sample-embedded", ex, connection.Key, code: client.Session);
            }
        }
    }

    // ---------------- 配置 ----------------

    public AppConfig Config { get; }

    public ObservableCollection<TaskConfig> Tasks { get; }

    public TaskConfig? SelectedTask
    {
        get => _selectedTask;
        set
        {
            if (SetProperty(ref _selectedTask, value))
            {
                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(HasNoSelection));
                OnPropertyChanged(nameof(CanDeleteSelected));
                OnPropertyChanged(nameof(CanMoveSelected));
                OnPropertyChanged(nameof(CanChangeSelectedKind));
            }
        }
    }

    public bool HasSelection => SelectedTask is not null;

    public bool HasNoSelection => SelectedTask is null;

    /// <summary>
    /// 选中的任务能不能删。收尾任务恒为 false —— 每通道恰好一条、由系统维护
    /// （见《任务类型与收尾计划书》§3 D4）。界面据此置灰，方法里再拒一次。
    /// </summary>
    public bool CanDeleteSelected => SelectedTask is not null && !TaskTypeResolver.IsFinish(SelectedTask);

    /// <summary>选中任务能不能上移/下移：收尾恒在末位，不参与排序。</summary>
    public bool CanMoveSelected => SelectedTask is not null && !TaskTypeResolver.IsFinish(SelectedTask);

    /// <summary>选中任务能不能改类型：收尾任务不能改（它没有别的类型可选）。</summary>
    public bool CanChangeSelectedKind => SelectedTask is not null && !TaskTypeResolver.IsFinish(SelectedTask);

    /// <summary>下拉选项源：Key 为配置值，Value 为中文显示名。</summary>
    public IReadOnlyList<KeyValuePair<string, string>> WaitModeItems => WaitModes.Items;

    /// <summary>任务类型单选的可选项：**只有脚本与等待**，收尾不在其中（系统维护）。</summary>
    public IReadOnlyList<KeyValuePair<string, string>> TaskKindItems => TaskKinds.Selectable;

    /// <summary>等待任务的时机下拉（连接后 / 连接前）。</summary>
    public IReadOnlyList<KeyValuePair<string, string>> WaitTimingItems => WaitTimings.Items;

    /// <summary>收尾动作下拉（无操作 / 断开通道 / 注销通道）。</summary>
    public IReadOnlyList<KeyValuePair<string, string>> PostTaskActionItems => SessionFinishModes.Items;

    public IReadOnlyList<KeyValuePair<string, string>> TimeoutActionItems => TimeoutActions.Items;

    public IReadOnlyList<KeyValuePair<string, string>> ThemeItems => AppConfig.ThemeItems;

    /// <summary>窗口背景下拉的取值（亚克力 / 云母 / 云母 Alt / 纯色，顺序即下拉顺序）。</summary>
    public IReadOnlyList<KeyValuePair<string, string>> BackdropItems => WindowBackdrops.Items;

    /// <summary>「设置 → 关于」里更新渠道下拉框的选项（正式版 / 测试版）。</summary>
    public IReadOnlyList<KeyValuePair<string, string>> UpdateChannelItems => UpdateChannels.Items;

    /// <summary>启动时检查更新的三种方式（不检查 / 通知 / 自动下载）。</summary>
    public IReadOnlyList<KeyValuePair<string, string>> UpdateCheckModeItems => UpdateCheckModes.Items;

    /// <summary>检查更新与下载时走的代理（系统 / 自定义 / 不使用）。</summary>
    public IReadOnlyList<KeyValuePair<string, string>> UpdateProxyModeItems => UpdateProxyModes.Items;

    // ---------------- 运行状态 ----------------

    /// <summary>
    /// 取某任务「上次运行期间新出现的进程」候选（界面「从上次运行填入」用）。
    ///
    /// <para>两个来源合并：本地执行路径读本进程里的 <c>ScriptRunner</c>；远程通道读各通道
    /// <c>status.json</c> 回传的候选（采集发生在代理进程，只能靠桥带回来）。
    /// 按镜像名去重 —— 同一个进程在两条路上都被记到并不稀奇。</para>
    /// </summary>
    public IReadOnlyList<ProcessSnapshotEntry> CandidateProcessesFor(string? taskName)
    {
        var merged = new List<ProcessSnapshotEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var name = (taskName ?? string.Empty).Trim();

        void Add(int pid, string imageName)
        {
            var text = (imageName ?? string.Empty).Trim();
            if (text.Length == 0 || !seen.Add(text))
            {
                return;
            }

            merged.Add(new ProcessSnapshotEntry(pid, 0, text));
        }

        foreach (var item in _runner?.CandidatesFor(name) ?? Array.Empty<ProcessSnapshotEntry>())
        {
            Add(item.Pid, item.Name);
        }

        foreach (var session in _sessions)
        {
            var candidates = session.LastCandidates;
            if (candidates is null)
            {
                continue;
            }

            foreach (var candidate in candidates)
            {
                // 旧代理不带任务名：宁可给出来让用户判断，也不要静默丢掉
                if (candidate.Task.Length > 0
                    && !string.Equals(candidate.Task, name, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                Add(candidate.Pid, candidate.Name);
            }
        }

        return merged;
    }

    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (SetProperty(ref _isRunning, value))
            {
                OnPropertyChanged(nameof(CanEdit));
                OnPropertyChanged(nameof(CanAddTaskToScope));
                OnPropertyChanged(nameof(CanStart));
                OnPropertyChanged(nameof(CanPause));
                OnPropertyChanged(nameof(CanStop));

                // 「执行中（N 块并行）」/「已完成」这类聚合文案取决于它
                RaisePanelChanged();
                OnPropertyChanged(nameof(IsRunFocus));
                OnPropertyChanged(nameof(CurrentTaskDisplay));
            }
        }
    }

    /// <summary>P0-C2：运行中且有活动项时，状态栏/详情栏进入运行焦点布局。</summary>
    public bool IsRunFocus => IsRunning;

    /// <summary>当前执行项的可读名称（状态栏与队列高亮共用同一来源）。</summary>
    public string CurrentTaskDisplay => PanelCurrentTask;

    public bool CanEdit => !IsRunning;

    public bool CanStart => !IsRunning;

    public bool CanPause => IsRunning;

    public bool CanStop => IsRunning;

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string CurrentTaskName
    {
        get => _currentTaskName;
        private set => SetProperty(ref _currentTaskName, value);
    }

    public string ElapsedText
    {
        get => _elapsedText;
        private set => SetProperty(ref _elapsedText, value);
    }

    public string ProgressText
    {
        get => _progressText;
        private set => SetProperty(ref _progressText, value);
    }

    private readonly LogDisplayWindow<LogLineView> _displayLogs;
    public ObservableCollection<string> LogLines => _displayLogs.Visible;

    /// <summary>O2：按级别筛选后的只读展示集合；原始 <see cref="LogLines"/> / 磁盘日志不变。</summary>
    public ObservableCollection<LogLineView> FilteredLogLines => _displayLogs.Filtered;
    internal void AttachLogPage() => _displayLogs.Attach();
    internal void DetachLogPage() => _displayLogs.Detach();

    private string _logLevelFilter = "all";

    /// <summary>all / warnings / errors（页面 DropDownButton 写，VM 只重算展示集合）。</summary>
    public string LogLevelFilter
    {
        get => _logLevelFilter;
        set
        {
            if (!SetProperty(ref _logLevelFilter, value))
            {
                return;
            }

            ApplyLogFilter();
        }
    }

    private void ApplyLogFilter()
    {
        if (!_dispatcher.HasThreadAccess)
        {
            Post(ApplyLogFilter);
            return;
        }
        _displayLogs.Filter(_logLevelFilter);
    }

    internal IReadOnlyList<RuntimeStatsRun> StatsRuns { get; private set; } = Array.Empty<RuntimeStatsRun>();
    internal DateTime StatsThrough { get; private set; } = DateTime.Today;
    internal event Action? StatsUpdated;
    internal event Action? StatsRefreshFailed;
    internal bool HasStatsTimeline { get; private set; }

    internal void ReleaseUnusedTimeline()
    {
        if (StatsUpdated is not null) return;
        HasStatsTimeline = false;
        StatsRuns = Array.Empty<RuntimeStatsRun>();
    }

    /// <summary>首页展示的累计平均耗时，按任务执行次数加权。</summary>
    public string StatsAverageText { get; private set; } = "00:00";

    /// <summary>
    /// 「运行日志」页上那句提示：开发者模式关着、并且确实藏过诊断行时才显示，
    /// 说明它们去哪儿了、要打开哪个开关。
    ///
    /// 加"确实藏过"这个条件是刻意的：从没挂过内嵌画面、也没写过内存探针行时，
    /// 页面上凭空多一行提示只是噪声。
    /// </summary>
    public Visibility DiagnosticLogHintVisibility =>
        !Config.DeveloperMode && _displayLogs.HasHidden ? Visibility.Visible : Visibility.Collapsed;

    public event EventHandler<int>? ShutdownPromptRequested;
    public event EventHandler<string>? StopNoticeRequested;
    public event EventHandler? StopFallbackRequested;

    /// <summary>停止完成/失败时由主窗口转达给任务页（详情栏 InfoBar）。</summary>
    public void NotifyStopNotice(string message) => StopNoticeRequested?.Invoke(this, message);

    /// <summary>3s 内没有停止回执：任务页显示「重试停止」降级入口。</summary>
    public void NotifyStopFallback() => StopFallbackRequested?.Invoke(this, EventArgs.Empty);

    public event EventHandler<string>? RequestNavigation;

    // ---------------- 启动 ----------------


    /// <summary>
    /// 启动时清理超期的外部日志文件 —— **按通道各自保留最近 KeepFiles 份**。
    ///
    /// 为什么放在启动而不是运行期：清理只在“天数变多”时才有意义，
    /// 一天跑一次足够；运行期去动文件既没必要，还可能和正在写的脚本抢句柄。
    ///
    /// 全程静默：清理失败只是少清一点旧文件，绝不能因为它让启动失败。
    /// </summary>
    private void PruneExternalLogsQuietly()
    {
        var correlation = Guid.NewGuid().ToString("N")[..12];
        try
        {
            var result = ExternalLogStore.Prune(Config.ExternalLogKeepFiles, correlation);
            if (result.Deleted > 0 || result.HasFailures)
            {
                AppendLog("外部日志清理：" + result.Summary());
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("external-log-store.startup-cleanup", error, correlation);
        }
    }
    public void Initialize()
    {
        AppendLog("程序启动。");
        AppendLog($"配置文件：{_configManager.ConfigPath}");
        AppendLog($"日志目录：{_logger.LogDir}");
        AppendLog($"资源目录：{AppPaths.AssetsDir}");

        // 启动顺手清一次超期的外部日志（每通道各留最近 KeepFiles 份）。
        // 只清文件、不碰任何运行状态；失败也只是少清一点，不影响启动。
        PruneExternalLogsQuietly();

        // 更新装完之后留下的安装包：安装器运行时它被占着删不掉，只能等这一次启动删。
        // 后台跑 —— 删几十 MB 不该拖慢启动（也一样失败不报错，只写一行日志）。
        _ = Task.Run(CleanupUpdatePackagesQuietly);

        RefreshStats();
        ReloadChannels(refreshReadiness: false);
        SelectedTask = ScopeTasks.FirstOrDefault();

        // 自动保存从这里开始生效：此前的一切赋值都是程序自己的加载与规整，不该写盘。
        EnableAutoSave();
        InitializeCalendarClock();

        // 遥测只在主控端运行；代理模式/自检会话由 ShouldRun 单入口拦截。
        Services.TelemetryService.Start(Config);

        // 默认勾选「通道账户密码永不过期」：错开几秒，把已添加进 Yomori 的本机本地
        // 通道账户幂等补一次标志位。账户快照此刻（UI 线程）取好，后面整段在线程池跑，
        // 不碰绑定属性；失败只写运行日志，不阻塞启动、也不动凭据管理器里的密码。
        var policyAccounts = GetChannelPolicyAccounts();
        if (Config.Rdp.ChannelPasswordNeverExpires && policyAccounts.Count > 0)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(ChannelPolicyStartupDelaySeconds)).ConfigureAwait(false);
                    var result = await ApplyChannelPasswordPolicyAsync(policyAccounts, true).ConfigureAwait(false);
                    AppendLog("[账户策略] 启动巡检：" + result.Summary);
                }
                catch (Exception ex)
                {
                    FailureLog.Write("account-policy.startup-check", ex,
                        level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                    var detail = ex.Message.Length == 0 ? ex.GetType().Name : ex.Message;
                    AppendLog("[账户策略] 启动巡检失败：" + detail);
                }
            });
        }

        _memorySampleTimer = _dispatcher.CreateTimer();
        _memorySampleTimer.Interval = TimeSpan.FromMinutes(1);
        _memorySampleTimer.Tick += (_, _) => LogMemorySample();
        _memorySampleTimer.Start();

        if (Config.AutoStartTasks && TryScheduleLegacyAutoStart())
        {
            AppendLog("已启用程序启动后自动开始执行任务。");
            _ = Task.Run(async () =>
            {
                await Task.Delay(1500);
                Post(Start);
            });
        }
    }

    // ---------------- 通道账户密码策略 ----------------

    private const int ChannelPolicyStartupDelaySeconds = 3;

    /// <summary>
    /// 取得「已添加进 Yomori 且允许维护」的通道账户快照。必须在 UI 线程调用：
    /// <c>Config.Rdp.Channels</c> 是普通 List，跨线程读它属于自找麻烦。
    /// </summary>
    public IReadOnlyList<string> GetChannelPolicyAccounts() =>
        LocalUserPasswordPolicy.CollectChannelAccounts(Config.Rdp.Channels, Environment.MachineName);

    /// <summary>
    /// 把标志位对齐到目标状态。整段在线程池跑，不读写任何绑定属性；
    /// 返回的结果由调用方自己收口回 UI 线程（await 的续体在 WinUI 3 不保证回界面线程）。
    /// </summary>
    public Task<(bool AllOk, string Summary, int Changed)> ApplyChannelPasswordPolicyAsync(
        IReadOnlyList<string> accounts, bool neverExpires, string? correlation = null) =>
        Task.Run(() => LocalUserPasswordPolicy.Apply(accounts, neverExpires, correlation));

    /// <summary>
    /// 保存凭据之后的静默补置：新增账户也算「添加进 Yomori」，不能等下次启动才生效。
    /// fire-and-forget，失败只记日志，不打断保存流程、不改配置。
    /// </summary>
    private void MaintainChannelPasswordPolicyQuietly(string source)
    {
        if (!Config.Rdp.ChannelPasswordNeverExpires)
        {
            return;
        }

        var accounts = GetChannelPolicyAccounts();
        if (accounts.Count == 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var result = await ApplyChannelPasswordPolicyAsync(accounts, true).ConfigureAwait(false);
                AppendLog($"[账户策略] {source}：{result.Summary}");
            }
            catch (Exception ex)
            {
                FailureLog.Write("account-policy.maintain", ex, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                var detail = ex.Message.Length == 0 ? ex.GetType().Name : ex.Message;
                AppendLog($"[账户策略] {source} 失败：{detail}");
            }
        });
    }

    // ---------------- 任务编辑（在选中的执行通道内编排） ----------------

    /// <summary>在当前执行通道下新建一个任务（默认「本地执行」，免得忘了选通道就悄悄跑远程）。</summary>
    public void AddTaskToScope()
    {
        var scope = _selectedScope;
        if (scope is null || !scope.CanAddTask)
        {
            return;
        }

        var task = new TaskConfig
        {
            Enabled = true,
            TaskKind = TaskKinds.Script,
            Name = $"新任务{Tasks.Count + 1}",
            ScriptPath = string.Empty,
            Order = Tasks.Count + 1,
            TimeoutMinutes = 30,
            TimeoutAction = TimeoutActions.KillAndContinue,
            WaitMode = WaitModes.DirectProcess,
            ConcurrentPolicy = ConcurrentPolicies.WaitAll,
            ChannelId = scope.Id,
        };

        task.McpTaskId = Guid.NewGuid().ToString("N");
        Tasks.Add(task);

        // 这条通道第一次有任务 → 同时补上那条固定的收尾任务（每通道恰好一条，见 §3 D4）
        var created = TaskScopePlanner.EnsureFinishTask(Tasks, scope.Id, Config.Rdp.Channels);
        if (created is not null)
        {
            AppendLog($"[任务] 已为「{scope.Name}」补上收尾任务（默认无操作），可随时在最后一行选择收尾动作。");
        }

        TaskScopePlanner.NormalizeOrdersByChannel(Tasks, Config.Rdp.Channels);
        RefreshChannelScopes();
        SelectedTask = task;
    }

    /// <summary>
    /// P0-C1：按当前选中项的位置新建任务（脚本 / 等待）。
    /// 有选中项 → 插到它下方（选中的是子任务时插到其父任务之后）；无选中 → 队列末尾。
    /// </summary>
    public TaskConfig? AddTaskRelativeToSelection(string kind, LaunchProject? project = null, bool append = false)
    {
        var scope = _selectedScope;
        if (scope is null || !scope.CanAddTask || !CanEdit)
        {
            return null;
        }

        var normalized = TaskKinds.Normalize(kind);
        var task = new TaskConfig
        {
            Enabled = true,
            TaskKind = normalized,
            Name = project?.Name ?? (normalized == TaskKinds.Wait ? $"新等待{Tasks.Count + 1}" : $"新任务{Tasks.Count + 1}"),
            ScriptProjectId = project?.Id,
            ScriptPath = string.Empty,
            Order = Tasks.Count + 1,
            TimeoutMinutes = 30,
            TimeoutAction = TimeoutActions.KillAndContinue,
            WaitMode = WaitModes.DirectProcess,
            ConcurrentPolicy = ConcurrentPolicies.WaitAll,
            ChannelId = scope.Id,
        };

        var insertAt = Tasks.Count;
        if (!append && SelectedTask is { } anchor
            && string.Equals(TaskScopePlanner.NormalizeId(anchor.ChannelId), scope.Id, StringComparison.OrdinalIgnoreCase))
        {
            var anchorIndex = Tasks.IndexOf(anchor);
            if (anchorIndex >= 0)
            {
                insertAt = Math.Clamp(anchorIndex + 1, 0, Tasks.Count);
            }
        }

        if (task.IsScriptTask) task.McpTaskId = Guid.NewGuid().ToString("N");
        Tasks.Insert(insertAt, task);

        var created = TaskScopePlanner.EnsureFinishTask(Tasks, scope.Id, Config.Rdp.Channels);
        if (created is not null)
        {
            AppendLog($"[任务] 已为「{scope.Name}」补上收尾任务（默认无操作）。");
        }

        TaskScopePlanner.NormalizeOrdersByChannel(Tasks, Config.Rdp.Channels);
        RefreshChannelScopes();
        SelectedTask = task;
        return task;
    }

    /// <summary>P0-C1：在选中父任务下追加一个子任务；无选中/收尾/执行中返回 null。</summary>
    public SubtaskConfig? AddSubtaskToSelectedParent()
    {
        if (SelectedTask is not { IsFinishTask: false } parent || IsRunning)
        {
            return null;
        }

        var draft = parent.Subtasks.Select(step => step.Clone()).ToList();
        var created = new SubtaskConfig
        {
            Name = $"子任务{draft.Count + 1}",
            Kind = SubtaskConfig.ScriptKind,
            ScriptPath = string.Empty,
        };
        draft.Add(created);

        if (!TrySaveSubtasks(parent, draft))
        {
            return null;
        }

        return created;
    }

    /// <summary>P0-C1：撤销「新建任务」——把刚插入的那条移除。</summary>
    public void RemoveTaskForUndo(TaskConfig task)
    {
        if (!Tasks.Remove(task))
        {
            return;
        }

        TaskScopePlanner.NormalizeOrdersByChannel(Tasks, Config.Rdp.Channels);
        RefreshChannelScopes();
        if (ReferenceEquals(SelectedTask, task))
        {
            SelectedTask = ScopeTasks.FirstOrDefault();
        }
    }

    /// <summary>P0-C1：撤销删除任务时按原位置放回。</summary>
    public void RestoreTask(TaskConfig task, int index)
    {
        if (Tasks.Contains(task))
        {
            return;
        }

        Tasks.Insert(Math.Clamp(index, 0, Tasks.Count), task);
        TaskScopePlanner.NormalizeOrdersByChannel(Tasks, Config.Rdp.Channels);
        RefreshChannelScopes();
        SelectedTask = task;
    }

    /// <summary>P0-C1：撤销删除子任务时按原位置放回。</summary>
    public bool RestoreSubtask(TaskConfig parent, SubtaskConfig subtask, int index)
    {
        if (parent.Subtasks.Any(step => string.Equals(step.Id, subtask.Id, StringComparison.Ordinal)))
        {
            return false;
        }

        var draft = parent.Subtasks.ToList();
        draft.Insert(Math.Clamp(index, 0, draft.Count), subtask);
        return TrySaveSubtasks(parent, draft);
    }

    /// <summary>
    /// 改选中任务的类型。**收尾不在可选项里**（界面没有这个选项），这里再拒一次 ——
    /// 界面没有入口不等于代码层面安全（导入、批量操作、将来的快捷键都可能绕过）。
    /// </summary>
    public void SetSelectedTaskKind(string kind)
    {
        var task = SelectedTask;
        if (task is null)
        {
            return;
        }

        if (!TaskScopePlanner.SetTaskKind(Tasks, task, kind, Config.Rdp.Channels))
        {
            AppendLog($"[任务] 「{task.DisplayName}」的类型不能改成 {TaskKinds.Label(kind)}"
                      + (TaskTypeResolver.IsFinish(task) ? "（收尾任务由系统固定维护）。" : "。"));
            return;
        }

        SaveConfig();
        RefreshScopeTasks();
        RaiseTaskDerivedChanged();
    }

    /// <summary>改选中任务某条"按类型才有意义"的字段后，统一刷新界面派生文本。</summary>
    public void RaiseTaskDerivedChanged()
    {
        OnPropertyChanged(nameof(SelectedTask));
        OnPropertyChanged(nameof(CanDeleteSelected));
        OnPropertyChanged(nameof(CanMoveSelected));
        OnPropertyChanged(nameof(CanChangeSelectedKind));
    }

    public void DeleteSelectedTask()
    {
        if (SelectedTask is null)
        {
            return;
        }

        // 收尾任务不可删：每通道恰好一条，删了队列就没有收尾这一步。
        // 按钮已经置灰，这里是第二道闸（界面状态从来不是闸门）。
        if (TaskTypeResolver.IsFinish(SelectedTask))
        {
            AppendLog("[任务] 收尾任务固定存在，不可删除。");
            return;
        }

        var scopeId = TaskScopePlanner.NormalizeId(SelectedTask.ChannelId);
        var index = TaskScopePlanner.TasksForScope(Tasks, scopeId).IndexOf(SelectedTask);

        Tasks.Remove(SelectedTask);
        TaskScopePlanner.NormalizeOrdersByChannel(Tasks, Config.Rdp.Channels);

        // 选中同通道里的下一个（没有就上一个）：跨通道选中会让表单看起来"跳到别处"
        var remaining = TaskScopePlanner.TasksForScope(Tasks, scopeId);
        SelectedTask = remaining.Count == 0
            ? null
            : remaining[Math.Min(Math.Max(index, 0), remaining.Count - 1)];

        RefreshChannelScopes();
    }

    /// <summary>通道内上移 / 下移（delta = -1 / +1）—— 只与同通道内相邻的一项交换，别的通道不受影响。</summary>
    public void MoveSelectedTaskInScope(int delta) => MoveTaskByOffset(delta);

    /// <summary>拖动任务到当前通道的指定位置，复用任务移动和保存回拨逻辑。</summary>
    public void MoveTaskInScopeTo(TaskConfig? task, int targetIndex) => MoveTaskToIndex(task, targetIndex);

    /// <summary>
    /// 把选中任务改派到另一条执行通道（含「本地执行」），落到目标通道末尾。
    /// 改完自动切到目标通道 —— 否则任务会从当前列表里凭空消失，看着像被删了。
    /// </summary>
    public void MoveSelectedTaskToScope(string targetScopeId)
    {
        if (SelectedTask is { } task)
        {
            MoveTaskToScope(task, targetScopeId);
        }
    }

    /// <summary>P0-C2：把指定任务改派到目标通道（跨通道拖拽用，不依赖当前选中项）。</summary>
    public void MoveTaskToScope(TaskConfig task, string targetScopeId) =>
        TryMoveTaskToScope(task, targetScopeId);

    internal bool TryMoveTaskToScope(TaskConfig task, string targetScopeId, string? correlation = null,
        bool restoreMissingScope = false) => MoveTaskAcrossScopes(task, targetScopeId, correlation);

    /// <summary>
    /// 有没有"真能跑起来"的脚本任务。
    ///
    /// <para>判据必须只看 <c>script</c> 类型：等待与收尾任务没有脚本路径，
    /// 沿用"任意一条路径非空"会把只含等待/收尾的通道判成"没有可用配置"，直接不让开始执行。</para>
    /// </summary>
    public bool HasUsableTaskConfig() => TaskCompatibilityGuard.HasRunnableOrBlockedTask(Tasks);

    private void LogCompatibilityRejection(string entryPoint, TaskCompatibilityIssue issue)
    {
        var taskId = issue.TaskId.Length == 0 ? "未分配" : issue.TaskId;
        AppendLog($"[兼容检查] 任务 ID {taskId}，入口 {entryPoint}：{issue.Reason}");
    }

    private static TaskCompatibilityIssue? FirstRemoteCompatibilityIssue(ExecutionPlan plan) =>
        TaskCompatibilityGuard.FirstEnabledIssue(plan.ToLaunch.SelectMany(entry => entry.Tasks));

    // ---------------- 配置读写 ----------------
    // 手动保存、编辑和自动保存共用一个协调器，只有宿主回调执行文件提交。

    /// <summary>
    /// 立即落盘（会写运行日志）。留给"确实需要当场写完"的位置：
    /// 开始执行、导入配置、通道增删、设置页里那些拨了就该立刻生效的开关。
    /// </summary>
    public bool SaveConfig() => SaveConfig(correlation: null);

    internal bool SaveConfig(string? correlation) =>
        ConfigSaveCoordinator.SaveNow(announce: true, correlation: correlation, retryOnFailure: _autoSaveEnabled);

    internal string? SetTaskLogModelEnabled(bool enabled) => SaveTaskLogModelSettings(enabled,
        enabled && Config.UseTaskLogModelForErrors);

    internal bool TrySetTelemetryUpload(bool enabled, bool uploadOnStartup, string correlation)
    {
        var previous = Config.TelemetryUploadChoice;
        if (previous == enabled) return true;
        if (!TrySaveEdit("settings.telemetry-upload", correlation, () => Config.TelemetryUploadChoice = enabled,
                () => Config.TelemetryUploadChoice = previous)) return false;

        if (enabled)
        {
            Config.TelemetryScriptLogStatus = "将在下次符合条件的每日启动时上报。";
            Services.TelemetryService.Start(Config, uploadOnStartup: uploadOnStartup);
        }
        else
        {
            Services.TelemetryService.Stop();
            Config.TelemetryScriptLogStatus = "使用数据统计与脚本日志上报已关闭。";
        }
        return true;
    }

    internal string? SetTaskLogModelErrorsEnabled(bool enabled) => SaveTaskLogModelSettings(Config.UseTaskLogModel, enabled);

    private string? SaveTaskLogModelSettings(bool enabled, bool errorsEnabled)
    {
        if (enabled && !TaskLogModel.Installed)
            return "请先导入 GPU 日志模型。";
        if (errorsEnabled && !enabled)
            return "请先开启 GPU 日志模型。";

        var previous = Config.UseTaskLogModel;
        var previousErrors = Config.UseTaskLogModelForErrors;
        if (!TrySaveEdit("settings.task-log-model", Guid.NewGuid().ToString("N"),
            apply: () =>
            {
                Config.UseTaskLogModel = enabled;
                Config.UseTaskLogModelForErrors = errorsEnabled;
            },
            rollback: () =>
            {
                Config.UseTaskLogModel = previous;
                Config.UseTaskLogModelForErrors = previousErrors;
            })) return "无法保存设置，已恢复原来的开关状态。";

        TaskLogModel.SetEnabled(enabled, errorsEnabled);
        if (previous != enabled) AppendLog(enabled ? "已开启 GPU 日志模型。" : "已关闭 GPU 日志模型。");
        if (previousErrors != errorsEnabled) AppendLog(errorsEnabled ? "已开启模型辅助识别异常。" : "已关闭模型辅助识别异常。");
        RefreshOpenStatsPage();
        return null;
    }

    internal bool TrySaveSubtasks(TaskConfig parent, List<SubtaskConfig> subtasks, string? correlation = null, bool fromMcp = false)
    {
        correlation ??= Guid.NewGuid().ToString("N")[..12];
        var rejected = IsRunning ? "running" : parent.IsFinishTask ? "finish-task" :
            !Tasks.Contains(parent) ? "missing-parent" : _applyingConfig ? "config-in-progress" : null;
        if (rejected is not null)
        {
            FailureLog.Write("task-edit.subtasks-" + rejected, correlation: correlation,
                observations: subtasks.Count, level: FailureLog.Level.Warning);
            return false;
        }
        var previous = parent.Subtasks;
        if (fromMcp)
            return SaveMcpConfiguration(() => parent.Subtasks = subtasks, () => parent.Subtasks = previous, tasksChanged: true);
        return TrySaveEdit("task-edit.subtasks", correlation, () => parent.Subtasks = subtasks, () => parent.Subtasks = previous);
    }

    internal bool TrySaveTaskToggles(IReadOnlyList<(TaskConfig Task, bool Enabled, bool Previous)> changes, string correlation)
    {
        if (changes.Count == 0) return true;
        var toggleChanges = changes
            .Select(change => new TaskToggleChange(change.Task, change.Enabled, change.Previous))
            .ToArray();
        return TaskToggleApplier.Apply(toggleChanges, correlation).Succeeded;
    }

    internal bool TrySaveEdit(string operation, string correlation, Action apply, Action rollback, bool syncStartup = true)
    {
        return ConfigSaveCoordinator.TrySaveEdit(operation, correlation, apply, rollback, syncStartup).Succeeded;
    }

    bool IConfigSaveHost.IsApplyingConfig => _applyingConfig;

    void IConfigSaveHost.SetApplyingConfig(bool applying) => _applyingConfig = applying;

    Action? IConfigSaveHost.ConfigSavedHandlers => ConfigSaved;

    void IConfigSaveHost.WriteFailure(string operation, Exception? error, string? correlation, bool warning) =>
        FailureLog.Write(operation, error, correlation, level: warning ? FailureLog.Level.Warning : FailureLog.Level.Error);

    bool ITaskToggleHost.IsRunning => IsRunning;

    bool ITaskToggleHost.IsApplyingConfig => _applyingConfig;

    bool ITaskToggleHost.ContainsTask(TaskConfig task) => Tasks.Contains(task);

    bool ITaskToggleHost.IsFinishTask(TaskConfig task) => task.IsFinishTask;

    void ITaskToggleHost.WriteValidationFailure(string operation, string correlation, int observations) =>
        FailureLog.Write(operation, correlation: correlation, observations: observations, level: FailureLog.Level.Warning);

    void ITaskToggleHost.WriteRestoreFailure(Exception error, string correlation) =>
        FailureLog.Write("task-edit.task-toggle-restore-item", error, correlation);

    // 导入任务清单会替换对象实例，旧撤销记录不能再应用到新清单。
    internal int TaskListRevision { get; private set; }

    /// <summary>每次配置成功写入 config.json 后触发（供任务页/通道页刷新「已保存」状态指示）。</summary>
    public event Action? ConfigSaved;

    /// <summary>
    /// 同步保存配置。保存期间抑制由重编序号、归一化和刷新绑定发出的自动保存通知。
    /// <paramref name="announce"/> 为 false 时仅在失败时提示用户。
    /// </summary>
    bool IConfigSaveHost.SaveConfigNow(bool announce, string? correlation, bool syncStartup)
    {
        var id = correlation ?? Guid.NewGuid().ToString("N");
        StopAutoSaveTimer(_autoSaveTimer);
        _applyingConfig = true;
        try
        {
            var stage = "config.prepare-task-orders";
            bool ordersChanged;
            try
            {
                ordersChanged = ConfigFileCommit.Write(Config, Tasks, _configManager, id,
                    syncStartup ? () => WindowsStartupService.Apply(Config.WindowsStartup, id) : null, out stage);
            }
            catch (Exception error)
            {
                FailureLog.Write(stage, error, id);
                if (announce)
                {
                    AppendLog($"保存配置失败：{error.Message}");
                    _ = DialogHelper.ShowMessageAsync("保存失败", $"保存配置失败：{error.Message}");
                }
                else ReportAutoSaveFailure(error, id);
                return false;
            }

            // 文件已替换。刷新失败不能向调用者报告写入失败或触发回拨。
            _windowPreferencesPending = false;
            if (_lastAutoSaveError.Length > 0)
                FailureLog.Write("config.save-recovered", correlation: _autoSaver.Correlation ?? id, level: FailureLog.Level.Info);
            _lastAutoSaveError = string.Empty;
            try { _agentSessions.ReconcileBindings(Config.Rdp.Channels, ChannelFromSettings()); }
            catch (Exception error) { FailureLog.Write("config.reconcile-agent-endpoints", error, id); }
            try
            {
                if (announce) AppendLog("配置已保存。");
                if (ordersChanged) RefreshScopeTasks();
            }
            catch (Exception error)
            {
                FailureLog.Write("config.refresh-after-save", error, id);
            }
            return true;
        }
        finally { _applyingConfig = false; }
    }

    // ---------------- 自动保存 ----------------

    /// <summary>
    /// 开启自动保存。调用时机：<see cref="Initialize"/> 末尾 —— 配置已加载、通道已重建，
    /// 之后的每一次界面改动都会被排进落盘队列。
    ///
    /// <para>四个触发源见各订阅处；结构变更（通道增删、导入）走的是 <c>List</c> 与
    /// <c>Clear()</c>，不产生可用的集合通知，那些位置本来就显式调 <see cref="SaveConfig"/>。</para>
    /// </summary>
    public void EnableAutoSave()
    {
        if (_autoSaveEnabled)
        {
            return;
        }

        _autoSaveEnabled = true;

        Tasks.CollectionChanged += OnTasksCollectionChanged;
        foreach (var task in Tasks)
        {
            HookTask(task);
        }

        Config.PropertyChanged += OnConfigChangedForAutoSave;
        HookRdpForAutoSave();
    }

    /// <summary>
    /// 立即写完待存的改动（不等待去抖窗口）。退出前必须调一次 ——
    /// 用户改完 0.3 秒就关窗口时，计时器还没触发。
    /// </summary>
    public void FlushAutoSave()
    {
        if (_autoSaveEnabled) ConfigSaveCoordinator.ApplyPending(flush: true);
    }

    private void ScheduleAutoSave()
    {
        if (!_autoSaveEnabled) return;
        if (!_dispatcher.HasThreadAccess)
        {
            // 即使排队失败或退出抢在回调前执行，下一次保存仍会收到后台编辑。
            _autoSaver.DeferEdit();
            if (!EnqueueUi(ApplyDeferredConfigEdit, operation: "schedule-config-autosave"))
                FailureLog.Write("config.autosave-dispatch-rejected", level: FailureLog.Level.Warning);
            return;
        }

        if (!_applyingConfig && _autoSaver.MarkDirty()) RestartAutoSaveTimer();
    }

    private void ApplyDeferredConfigEdit()
    {
        if (_autoSaver.AcceptDeferredEdit()) RestartAutoSaveTimer();
    }

    private void RestartAutoSaveTimer()
    {
        var stage = "config.create-autosave-timer";
        try
        {
            if (_autoSaveTimer is null)
            {
                var timer = _dispatcher.CreateTimer();
                timer.Interval = TimeSpan.FromMilliseconds(_autoSaver.DelayMs);
                timer.IsRepeating = false;
                timer.Tick += OnAutoSaveTick;
                _autoSaveTimer = timer;
            }
            stage = "config.restart-autosave-timer";
            _autoSaveTimer.Stop();
            _autoSaveTimer.Start();
            _autoSaveScheduled = true;
        }
        catch (Exception error)
        {
            FailureLog.Write(stage, error, _autoSaver.Correlation);
            ReportAutoSaveFailure(error, _autoSaver.Correlation);
        }
    }

    private void OnAutoSaveTick(DispatcherQueueTimer sender, object args)
    {
        if (!_autoSaveScheduled || !ReferenceEquals(sender, _autoSaveTimer)) return;
        StopAutoSaveTimer(sender);
        ConfigSaveCoordinator.ApplyPending();
    }

    private void StopAutoSaveTimer(DispatcherQueueTimer? timer)
    {
        _autoSaveScheduled = false;
        try { timer?.Stop(); }
        catch (Exception error) { FailureLog.Write("config.stop-autosave-timer", error, _autoSaver.Correlation); }
    }

    private void OnTasksCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (var item in e.OldItems)
            {
                UnhookTask(item as TaskConfig);
            }
        }

        if (e.NewItems is not null)
        {
            foreach (var item in e.NewItems)
            {
                HookTask(item as TaskConfig);
            }
        }

        // Reset（导入配置时的 Clear）没有 OldItems，也无从摘订阅：旧对象随集合一起放掉即可，
        // 紧接着的 Add 会各自挂上（HookTask 自身幂等）。
        ScheduleAutoSave();
    }

    /// <summary>挂任务字段变更。先 <c>-=</c> 再 <c>+=</c>，重复挂载也只会有一份订阅。</summary>
    private void HookTask(TaskConfig? task)
    {
        if (task is null)
        {
            return;
        }

        task.PropertyChanged -= OnTaskChangedForAutoSave;
        task.PropertyChanged += OnTaskChangedForAutoSave;
    }

    private void UnhookTask(TaskConfig? task)
    {
        if (task is null)
        {
            return;
        }

        task.PropertyChanged -= OnTaskChangedForAutoSave;
    }

    /// <summary>
    /// 挂通道相关变更：<c>RdpConfig</c> 自身的字段（设置页的全局 RDP 选项）与每条通道的字段。
    /// 通道列表本身是 <c>List</c>，增删不产生通知 —— 那些位置已显式落盘。
    /// </summary>
    private void HookRdpForAutoSave()
    {
        if (!_autoSaveEnabled)
        {
            return;
        }

        var rdp = Config.Rdp;
        if (rdp is null)
        {
            return;
        }

        rdp.PropertyChanged -= OnNestedConfigChangedForAutoSave;
        rdp.PropertyChanged += OnNestedConfigChangedForAutoSave;

        foreach (var channel in rdp.Channels)
        {
            HookChannel(channel);
        }
    }

    private void HookChannel(RdpChannel? channel)
    {
        if (channel is null)
        {
            return;
        }

        channel.PropertyChanged -= OnNestedConfigChangedForAutoSave;
        channel.PropertyChanged += OnNestedConfigChangedForAutoSave;
    }

    private void OnTaskChangedForAutoSave(object? sender, PropertyChangedEventArgs e)
    {
        // 排除纯界面瞬态字段（选中高亮 / 运行徽章 / 子任务折叠 / 通道显示名），避免切行或切页空转写盘
        switch (e.PropertyName)
        {
            case nameof(TaskConfig.IsSelected):
            case nameof(TaskConfig.IsCurrent):
            case nameof(TaskConfig.IsSubtaskExpanded):
            case nameof(TaskConfig.StatusTone):
            case nameof(TaskConfig.BadgeText):
            case nameof(TaskConfig.TogglePending):
            case nameof(TaskConfig.ChannelDisplay):
            case nameof(TaskConfig.ScopeOrder):
            case nameof(TaskConfig.ScopeOrderText):
            case nameof(TaskConfig.CanConfigurePreviewStall):
            case nameof(TaskConfig.AccessibleName):
                return;
        }

        ScheduleAutoSave();
    }

    private void OnNestedConfigChangedForAutoSave(object? sender, PropertyChangedEventArgs e) => ScheduleAutoSave();

    /// <summary>设置页直接绑到 <see cref="AppConfig"/> 的那些字段（关机 / 退出 / 自启 / 主题 / 更新…）。</summary>
    private void OnConfigChangedForAutoSave(object? sender, PropertyChangedEventArgs e) => ScheduleAutoSave();

    /// <summary>
    /// 自动保存失败的处理：写运行日志 + 铃铛里留一条（同标题就地替换，不会堆叠）。
    ///
    /// <para>⛔ 不弹对话框 —— 这里是从计时器回调进来，弹窗会和已打开的 ContentDialog
    /// 撞成 COMException（项目已知崩法）。失败意味着用户这次改动没进盘，所以必须留痕，
    /// 不能只在日志里说一句。</para>
    /// </summary>
    private void ReportAutoSaveFailure(Exception ex, string? correlation)
    {
        var message = ex.Message.Length == 0 ? ex.GetType().Name : ex.Message;

        if (string.Equals(message, _lastAutoSaveError, StringComparison.Ordinal))
        {
            return;
        }

        _lastAutoSaveError = message;
        try { AppendLog($"配置自动保存失败：{message}"); }
        catch (Exception error) { FailureLog.Write("config.autosave-report-log", error, correlation); }

        try
        {
            Notifications.AddIfNew(
                "配置自动保存失败",
                $"改动没能写入 config.json：{message}。程序仍在运行，但这部分改动会在退出后丢失。",
                AppNotificationKinds.Warning);
        }
        catch (Exception error)
        {
            FailureLog.Write("config.autosave-notification", error, correlation);
        }
    }

    /// <summary>
    /// 改主页大图后立刻落盘。
    ///
    /// 刻意不走 <see cref="SaveConfig"/>：那条路径会顺带重排任务序号、重新同步开机自启项，
    /// 换一张图不该牵动这些。这里只写 config.json。
    /// </summary>
    internal bool SaveHomeBanner(string path, string correlation)
    {
        var previous = Config.HomeBannerPath;
        if (string.Equals(previous, path, StringComparison.Ordinal)) return true;
        if (_applyingConfig)
        {
            FailureLog.Write("window.wallpaper-save-in-progress", correlation: correlation, level: FailureLog.Level.Warning);
            return false;
        }

        _applyingConfig = true;
        try
        {
            Config.HomeBannerPath = path;
            _configManager.Save(Config, correlation);
            _windowPreferencesPending = false;
            return true;
        }
        catch (Exception ex)
        {
            Config.HomeBannerPath = previous;
            FailureLog.Write("window.wallpaper-save-selection", ex, correlation);
            return false;
        }
        finally { _applyingConfig = false; }
    }

    /// <summary>
    /// 记录主窗口几何，用于下次启动时"记忆上次大小"。
    ///
    /// <paramref name="bounds"/> 为 null 表示当前处于最大化/最小化等"非还原"状态：
    /// 此时只更新 <see cref="WindowConfig.Maximized"/>，保留上一次的还原尺寸，
    /// 否则最大化状态下退出会把整屏尺寸当成小窗尺寸记下来。
    ///
    /// 这是随时可能发生的后台动作，所以：不写运行日志、不弹窗，值没变时连盘都不写。
    /// 注意它只改 <c>Config.Window</c>，不会顺带把任务列表的自动保存排队提前 ——
    /// 那些改动有自己的去抖窗口，这条路径不该替它们抢写盘。
    /// </summary>
    public void SaveWindowPlacement(WindowPlacement.Placement? bounds, bool maximized)
    {
        var window = Config.Window;

        if (bounds is null)
        {
            if (window.Maximized == maximized)
            {
                FlushWindowPreferences();
                return;
            }

            window.Maximized = maximized;
        }
        else
        {
            var placement = bounds.Value;
            if (window.X == placement.X && window.Y == placement.Y &&
                window.Width == placement.Width && window.Height == placement.Height &&
                window.Maximized == maximized)
            {
                FlushWindowPreferences();
                return;
            }

            window.X = placement.X;
            window.Y = placement.Y;
            window.Width = placement.Width;
            window.Height = placement.Height;
            window.Maximized = maximized;
        }

        SaveWindowPreference("window.save-placement");
    }

    /// <summary>
    /// 记录右侧「执行状态栏」的收起/展开状态。
    ///
    /// 与 <see cref="SaveWindowPlacement"/> / <see cref="SaveCloseAction"/> 同一类动作：
    /// 随手发生、不写运行日志、不弹窗，值没变时连盘都不写；只改 <c>Config.Window</c>。
    /// </summary>
    public void SaveSidebarCollapsed(bool collapsed)
    {
        if (Config.Window.SidebarCollapsed == collapsed)
        {
            FlushWindowPreferences();
            return;
        }

        Config.Window.SidebarCollapsed = collapsed;

        SaveWindowPreference("window.save-sidebar-state");
    }

    public void SaveNavPaneCollapsed(bool collapsed)
    {
        if (Config.Window.NavPaneCollapsed == collapsed)
        {
            FlushWindowPreferences();
            return;
        }

        Config.Window.NavPaneCollapsed = collapsed;

        SaveWindowPreference("window.save-navigation-state");
    }

    private bool _windowPreferencesPending;

    internal void FlushWindowPreferences()
    {
        if (_windowPreferencesPending) SaveWindowPreference("window.retry-preferences");
    }

    private void SaveWindowPreference(string operation)
    {
        _windowPreferencesPending = true;
        if (_applyingConfig) return;

        var correlation = Guid.NewGuid().ToString("N")[..12];
        _applyingConfig = true;
        try
        {
            _configManager.Save(Config, correlation);
            _windowPreferencesPending = false;
        }
        catch (Exception error) { FailureLog.Write(operation, error, correlation); }
        finally { _applyingConfig = false; }
    }

    /// <summary>
    /// 记录"点关闭按钮时的行为"（每次询问 / 收进状态栏 / 直接退出 / 按状态自动）。
    ///
    /// 与 <see cref="SaveWindowPlacement"/> 同一类动作：
    /// 随手发生、不写运行日志、不弹窗，值没变时连盘都不写；**只改 Config.Window**，
    /// 不牵动任务列表的自动保存（那边有自己的去抖窗口）。
    /// </summary>
    public bool SaveCloseAction(string action)
    {
        var normalized = Models.WindowConfig.NormalizeCloseAction(action);

        if (string.Equals(Config.Window.CloseAction, normalized, StringComparison.Ordinal))
        {
            return true;
        }

        var previous = Config.Window.CloseAction;
        var correlation = Guid.NewGuid().ToString("N")[..12];
        Config.Window.CloseAction = normalized;

        try
        {
            _configManager.Save(Config, correlation);
            return true;
        }
        catch (Exception error)
        {
            FailureLog.Write("settings.close-action-save", error, correlation);
            try { Config.Window.CloseAction = previous; }
            catch (Exception rollbackError) { FailureLog.Write("settings.close-action-rollback", rollbackError, correlation); }
            return false;
        }
    }

    /// <summary>设置页「关闭按钮」下拉框的选项。</summary>
    public IReadOnlyList<KeyValuePair<string, string>> CloseActionItems => Models.CloseDecision.Items;

    /// <summary>
    /// 关闭弹窗顶部那句"现在退掉会损失什么"。
    ///
    /// 必须区分本地与远程：本地任务会随主控端退出被清理，
    /// 而远程通道的任务跑在被控机的代理里，主控端退出不影响它们 —— 这两件事写错一句，
    /// 用户就会以为"点退出等于把挂机全停了"，或者反过来以为"退了它们还在跑"。
    /// </summary>
    public string DescribeRunningForClose()
    {
        if (!IsRunning)
        {
            return "当前没有任务在执行。";
        }

        var active = _sessions.Where(s => s.IsActive).ToList();
        var remaining = active.Sum(s => Math.Max(1, s.Total - s.Progress + 1));

        var text = remaining > 0 ? $"当前正在执行 {remaining} 个任务。" : "当前正在执行任务。";

        if (active.Any(s => !s.IsRemote))
        {
            text += "本地执行的任务会随退出中止。";
        }

        var remote = active.Where(s => s.IsRemote).Select(s => s.DisplayName).Distinct().ToList();
        if (remote.Count > 0)
        {
            text += $"通道「{string.Join("、", remote)}」的任务在被控机上继续跑。";
        }

        return text;
    }

    public async Task ExportConfigAsync()
    {
        TaskScopePlanner.NormalizeOrdersByChannel(Tasks, Config.Rdp.Channels);

        // 先问要带走什么，别一把梭全导 —— 分享文件时最容易出事的就是把本机的
        // 开机自启、窗口大小、密码一起发出去。
        var dialog = new ExportOptionsDialog();
        if (!await dialog.ShowDialogAsync() || dialog.Result is not { } options)
        {
            return;
        }

        var path = await DialogHelper.PickSaveFileAsync(
            "auto_script_config_share.json",
            ("JSON 配置文件", ".json"),
            ("所有文件", "."));

        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(BuildExport(options), new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }), new System.Text.UTF8Encoding(false));

            AppendLog($"配置已导出：{path}（{options.BuildNote()}）");
        }
        catch (Exception ex)
        {
            FailureLog.Write("config.export", ex);
            AppendLog($"导出配置失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 按勾选项拼出要导出的配置。
    ///
    /// 关键约束：**绝不改动运行期的 <see cref="Config"/>**。
    /// 密码是从凭据管理器现读、临时填进副本的；一旦就地改 Config，
    /// 后续任何一次 <c>SaveConfig()</c> 都会把明文密码写进 config.json —— 那就彻底破了
    /// "密码只存在凭据管理器里"这条底线。所以全程操作副本。
    /// </summary>
    private AppConfig BuildExport(ExportOptions options)
    {
        options.Normalize();

        var export = new AppConfig(options.IncludeTasks ? new List<TaskConfig>(Tasks) : new List<TaskConfig>())
        {
            ExportOptions = new ExportOptions
            {
                IncludeAppSettings = options.IncludeAppSettings,
                IncludeTasks = options.IncludeTasks,
                IncludeRemoteAccounts = options.IncludeRemoteAccounts,
                IncludePasswords = options.IncludePasswords,
            },
        };

        export.ExportOptions.Note = options.BuildNote();

        if (options.IncludeAppSettings)
        {
            export.Theme = Config.Theme;
            export.ShutdownAfterDone = Config.ShutdownAfterDone;
            export.ShutdownDelaySeconds = Config.ShutdownDelaySeconds;
            export.AutoExitAfterDone = Config.AutoExitAfterDone;
            export.AutoStartTasks = Config.AutoStartTasks;
            export.EnableTimeoutScreenshot = Config.EnableTimeoutScreenshot;
            export.EnableLogErrorScreenshot = Config.EnableLogErrorScreenshot;
            export.DeveloperMode = Config.DeveloperMode;
            export.ShowEmbeddedRdpFps = Config.ShowEmbeddedRdpFps;
            export.Window = Config.Window;
        }
        else
        {
            // 本体设置不带走时给一组无害的默认值，别沿用运行期的值：
            // 对方的导入会"只导入任务与远程设置"，但这份文件本身应该自洽。
            export.Theme = "system";
            export.ShutdownDelaySeconds = 60;
            export.EnableTimeoutScreenshot = true;
            export.Window = new WindowConfig();
        }

        // 开机自启动永远是「关」—— 分享配置时带上它，等于替别人把自启打开。
        export.WindowsStartup = false;

        export.Rdp = BuildExportRdp(options);

        return export;
    }

    /// <summary>
    /// 导出用的 RDP 块。
    ///
    /// 不勾「远程用户设置」时也要保留主机与账户名（用户明确要求：对方至少知道该连谁），
    /// 但密码一律不带。
    /// </summary>
    private RdpConfig BuildExportRdp(ExportOptions options)
    {
        if (!options.IncludeRemoteAccounts)
        {
            // 只留身份信息，行为相关的设置全部回到默认，避免把本机的行为带给别人。
            return new RdpConfig
            {
                Enabled = false,
                TargetHost = Config.Rdp.TargetHost,
                TargetUser = Config.Rdp.TargetUser,
                BridgePath = Config.Rdp.BridgePath,
                Channels = Config.Rdp.Channels
                    .Select(c => new RdpChannel
                    {
                        Id = c.Id,
                        Name = c.Name,
                        Host = c.Host,
                        User = c.User,
                        BridgePath = c.BridgePath,
                        // 凭据"已保存"是本机状态，不该让对方以为密码已经在这儿了
                        CredentialSaved = false,
                        Enabled = false,
                    })
                    .ToList(),
            };
        }

        var rdp = Config.Rdp.Clone() as RdpConfig ?? new RdpConfig();

        if (options.IncludePasswords)
        {
            // 从凭据管理器现取明文密码（含 127.0.0.2 → 127.0.0.1 升级回落兼容）
            rdp.ExportPassword = RdpSessionService.TryLoadPassword(rdp.TargetHost, rdp.TargetUser) ?? string.Empty;

            foreach (var channel in rdp.Channels)
            {
                channel.ExportPassword = RdpSessionService.TryLoadPassword(channel.Host, channel.User) ?? string.Empty;
            }
        }
        else
        {
            rdp.ExportPassword = string.Empty;
            foreach (var channel in rdp.Channels)
            {
                channel.ExportPassword = string.Empty;
                // 没带密码就别声称"凭据已存"，否则导入方会以为可以直接连
                channel.CredentialSaved = false;
            }

            rdp.CredentialSaved = false;
        }

        return rdp;
    }

    public async Task ImportConfigAsync()
    {
        // 执行中导入会把「正在跑的任务对象」从集合里换掉，通道侧的会话/代理状态与它对不上。
        // 与其让人卡在不知情的状态里，不如直接拦住（开始执行那里已有同样的守卫）。
        if (IsRunning)
        {
            AppendLog("导入配置失败：任务正在执行，请先停止再导入。");
            await DialogHelper.ShowMessageAsync("导入失败", "任务正在执行，请先点「停止」再导入配置。");
            return;
        }

        var path = await DialogHelper.PickOpenFileAsync(("JSON 配置文件", ".json"), ("所有文件", "."));
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        var correlation = Guid.NewGuid().ToString("N");
        var stage = "config.import-read";
        try
        {
            var text = File.ReadAllText(path);
            var imported = JsonSerializer.Deserialize<AppConfig>(text, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });

            if (imported is null)
            {
                throw new InvalidDataException("配置文件顶层结构不是对象");
            }

            imported.Sanitize();
            stage = "config.import-apply";

            // ⚠️ 顺序要紧：先解掉旧选中态，再动集合。
            //
            // 之前是「Tasks.Clear() → 填新任务 → RefreshChannelScopes() → 赋 SelectedTask」，
            // 于是 SelectedTask 在中途一直指着**已被 Clear 掉的旧 TaskConfig**（孤儿引用）。
            // 同一个对象还被 FormHost.DataContext 绑着两向 TextBox
            //（ProcessKeywordsText 的 setter 还会连带 OnPropertyChanged(ProcessKeywords)），
            // 一次赋值触发两轮回写，把这串放大。
            //
            // ⚠️⚠️ 但更要紧的是**线程**——2026-10-04 真正的根因，抛 0x8001010E：
            // 上面 `await DialogHelper.PickOpenFileAsync(...)` 用的是 Windows App SDK 1.8 的
            // FileOpenPicker，它返回的 awaitable **不捕获 SynchronizationContext**，
            // await 之后这段代码**不一定还在 UI 线程上**。而主页有
            // `x:Bind VM.Tasks.Count`，x:Bind 生成的 setter 就是 `TextBlock.set_Text`，
            // WinRT 对象只能在它所属的 UI 线程上碰。于是
            // `Tasks.Clear()` → `ClearItems()` → 触发 `Update_VM_Tasks_Count`
            // → `TextBlock.set_Text` → COMException 0x8001010E (RPC_E_WRONG_THREAD)。
            // 现场栈（startup_error.log，2026-10-04 21:15:18）：
            //   ImportConfigAsync → Tasks.Clear() → ClearItems()
            //   → HomePage.g.cs Update_VM_Tasks_Count → TextBlock.set_Text
            // 所以下面**凡是会动集合 / 触发绑定刷新的操作一律包进 RunOnUiThreadAsync**，
            // 不靠"我这里看起来是 UI 线程"的运气。
            await RunOnUiThreadAsync(() =>
            {
                // 先解掉旧选中态（旧引用当场断开），再换集合，最后按新集合重建选中态。
                SelectedTask = null;
                _selectedScope = null;

                // 任务清单。导出时没勾「任务设置」的话这份就是空的，
                // 那就**别把现有任务清掉** —— 空文件不该等价于"清空一切"。
                if (HasImportedTasks(imported))
                {
                    TaskListRevision++;
                    Tasks.Clear();
                    foreach (var task in imported.Tasks)
                    {
                        // Imported copies must not inherit an existing local settings grant.
                        if (task.IsScriptTask) task.McpTaskId = Guid.NewGuid().ToString("N");
                        Tasks.Add(task);
                    }
                }

                // 远程用户设置：导出时勾了才带，才导入。
                // 开机自启动永远不导入（分享文件里也永远是关的，兜个底）。
                if (imported.ExportOptions?.IncludeRemoteAccounts == true)
                {
                    ApplyImportedRdp(imported.Rdp);
                }

                TaskScopePlanner.NormalizeOrdersByChannel(Tasks, Config.Rdp.Channels);
                RefreshChannelScopes();
                ReloadChannels(refreshReadiness: false);
                SelectedTask = ScopeTasks.FirstOrDefault();
            });

            // 密码写进 Windows 凭据管理器，不进 config.json —— 这步**不能**放进上面的
            // UI 线程块（CredWrite 是同步 IO），也不能在 UI 线程外碰任何绑定属性。
            stage = "config.import-credentials";
            var (savedCredentials, savedChannels) = SaveImportedCredentials(imported, correlation);

            stage = "config.import-save";
            var saved = false;
            await RunOnUiThreadAsync(() =>
            {
                foreach (var channel in Config.Rdp.Channels.Where(channel => savedChannels.Contains(channel.Id)))
                    channel.CredentialSaved = true;
                saved = ConfigSaveCoordinator.SaveNow(announce: false, correlation: correlation);
                if (!saved) ScheduleAutoSave();
            });
            if (!saved) throw new IOException("配置已导入到当前会话，但暂未保存到磁盘。");

            AppendLog($"配置已导入并保存：{path}");
            AppendLog(DescribeImport(imported, savedCredentials));
        }
        catch (Exception ex)
        {
            FailureLog.Write(stage, ex, correlation);
            // ⚠️ 别只记 ex.Message：WinRT/COM 异常的 Message 经常是空串或一句没信息量的
            // 「该操作尝试访问的数据超出了有效范围」，落到日志里就是光秃秃一行
            // 「导入配置失败：」，完全看不出是哪一步炸的。类型名 + 栈 + 聚合内层一起记。
            var detail = DescribeException(ex);
            AppendLog($"导入配置失败：{detail}");
            await DialogHelper.ShowMessageAsync("导入失败", $"导入配置失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 导入文件里是否真的带了任务。
    ///
    /// 老版本导出、以及导出时没勾「任务设置」的文件，<c>tasks</c> 会是空数组。
    /// 那时**不能**把它当成"清空现有任务" —— 现在的做法是保持原样，
    /// 否则一次只想导入远程设置的操作会把任务清空。
    /// </summary>
    private static bool HasImportedTasks(AppConfig imported) =>
        imported.Tasks is { Count: > 0 };

    /// <summary>
    /// 把导入文件里的远程用户设置搬进 <see cref="Config"/>。
    /// 必须在 UI 线程调用（会动 Channels 集合与相关绑定）。
    /// </summary>
    private void ApplyImportedRdp(RdpConfig? source)
    {
        if (source is null)
        {
            return;
        }

        var rdp = Config.Rdp;

        rdp.Enabled = source.Enabled;
        rdp.TargetHost = source.TargetHost;
        rdp.BridgePath = source.BridgePath;
        rdp.TargetUser = source.TargetUser;
        rdp.SessionFinish = source.SessionFinish;
        rdp.NotifyOnTaskDone = source.NotifyOnTaskDone;
        rdp.NotifyOnChannelDone = source.NotifyOnChannelDone;
        rdp.NotifyOnAllDone = source.NotifyOnAllDone;
        rdp.NotifyLocalTaskDone = source.NotifyLocalTaskDone;

        // 刻意不导入 AutoReturnToControllerSession：它决定「谁的桌面被接管」，
        // 属于本机行为。跟着别人分享的配置文件走，等于让一份 json 把使用者的桌面顶掉。
        rdp.ConnectTimeoutSeconds = source.ConnectTimeoutSeconds;
        rdp.EmbedRemoteDesktop = source.EmbedRemoteDesktop;
        rdp.ClientMode = source.ClientMode;
        rdp.AudioEnabled = source.AudioEnabled;
        rdp.GfxEnabled = source.GfxEnabled;
        rdp.DecodeBackend = source.DecodeBackend;
        rdp.RenderBackend = source.RenderBackend;
        rdp.DesktopWidth = source.DesktopWidth;
        rdp.DesktopHeight = source.DesktopHeight;

        // 开机自启动属于本机行为，分享文件里永远是关的，别跟着打开
        rdp.CredentialSaved = false;

        if (source.Channels is { Count: > 0 })
        {
            rdp.Channels = source.Channels
                .Select(c => new RdpChannel
                {
                    Id = c.Id,
                    Name = c.Name,
                    Host = c.Host,
                    User = c.User,
                    BridgePath = c.BridgePath,
                    SessionFinish = c.SessionFinish,
                    DesktopWidth = c.DesktopWidth,
                    DesktopHeight = c.DesktopHeight,
                    Enabled = c.Enabled,
                    // 密码下一步才写进凭据管理器，这里先别声称已存
                    CredentialSaved = false,
                })
                .ToList();
        }
    }

    /// <summary>
    /// 把导入文件里的明文密码写进 Windows 凭据管理器（按 host|user 一条）。
    ///
    /// 返回成功保存的条数，用于给用户一句明确交代 ——
    /// "密码没保存进去"和"文件里根本没密码"是两回事，不说清楚会让人以为能直接连。
    /// 写完后导出用的临时字段要清掉，免得被后面的 <c>SaveConfig()</c> 带进 config.json。
    /// </summary>
    private (int Count, HashSet<string> Channels) SaveImportedCredentials(AppConfig imported, string correlation)
    {
        var channels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (imported.ExportOptions?.IncludePasswords != true)
        {
            return (0, channels);
        }

        var saved = 0;

        try
        {
            var rdp = imported.Rdp;
            if (rdp is null)
            {
                return (0, channels);
            }

            if (!string.IsNullOrEmpty(rdp.ExportPassword))
            {
                if (RdpCredentialStore.Write(rdp.TargetHost, rdp.TargetUser, rdp.ExportPassword))
                {
                    rdp.CredentialSaved = true;
                    saved++;
                }
                else FailureLog.Write("config.import-legacy-credential-rejected", correlation: correlation);
            }

            foreach (var channel in rdp.Channels ?? new List<RdpChannel>())
            {
                if (string.IsNullOrEmpty(channel.ExportPassword))
                {
                    continue;
                }

                if (!RdpCredentialStore.Write(channel.Host, channel.User, channel.ExportPassword))
                {
                    FailureLog.Write("config.import-channel-credential-rejected", correlation: correlation);
                    continue;
                }

                saved++;
                channels.Add(channel.Id);
            }
        }
        catch (Exception ex)
        {
            FailureLog.Write("config.import-credential-write", ex, correlation);
            // 密码保存失败不该让整个导入算失败：配置已经搬进来了，只是要重新输一次密码。
            AppendLog($"导入的密码没能存进凭据管理器（需要手动重输一次）：{ex.Message}");
        }
        finally
        {
            // 清掉临时字段：它们只属于导出产物，绝不能进 config.json
            if (imported.Rdp is { } rdp) rdp.ExportPassword = string.Empty;
            foreach (var channel in imported.Rdp?.Channels ?? new List<RdpChannel>())
            {
                channel.ExportPassword = string.Empty;
            }
        }

        return (saved, channels);
    }

    /// <summary>给用户一句"这次到底导入了什么"的实话，别让人猜。</summary>
    private static string DescribeImport(AppConfig imported, int savedCredentials)
    {
        var options = imported.ExportOptions;
        if (options is null)
        {
            return "导入说明：这份文件没有说明来源，只按旧规则导入任务配置；"
                + "自动关机、开机自启动、截图开关等本机设置保持不变。";
        }

        var parts = new List<string>();
        parts.Add(HasImportedTasks(imported)
            ? $"任务配置（{imported.Tasks.Count} 条）"
            : "未包含任务（本机任务保持不变）");

        if (options.IncludeRemoteAccounts)
        {
            parts.Add("远程用户设置");
        }

        if (options.IncludeAppSettings)
        {
            parts.Add("本体设置");
        }

        var text = "导入说明：" + string.Join("、", parts)
            + "。自动关机、开机自启动、截图开关等本机设置仍保持本机原值。";

        if (options.IncludePasswords)
        {
            text += savedCredentials > 0
                ? $"已把 {savedCredentials} 条密码存入 Windows 凭据管理器。"
                : "文件里没有可用的密码，远程连接需手动重输一次密码。";
        }

        return text;
    }

    /// <summary>
    /// 把异常摊开成能定位的一行串：类型 + 消息 + 栈 + AggregateException 内层。
    /// 栈只取本进程内的帧（WinRT 帧会淹掉真正的落点）。
    /// </summary>
    internal static string DescribeException(Exception ex)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(ex.GetType().FullName).Append(": ").AppendLine(ex.Message);

        if (ex is AggregateException agg && agg.InnerExceptions.Count > 0)
        {
            foreach (var inner in agg.InnerExceptions)
            {
                sb.Append("  -- 内层 --> ").AppendLine(inner.GetType().FullName + ": " + inner.Message);
            }
        }
        else if (ex.InnerException is not null)
        {
            sb.Append("  -- 内层 --> ").AppendLine(ex.InnerException.GetType().FullName + ": " + ex.InnerException.Message);
        }

        if (!string.IsNullOrWhiteSpace(ex.StackTrace))
        {
            sb.AppendLine(ex.StackTrace);
        }

        // 出错现场直接落一份到 startup_error.log —— 主日志会被后续行淹没，
        // 而这个文件是追加的、只记异常，不会被业务日志冲掉。
        AppPaths.WriteStartupError(ex);

        return sb.ToString();
    }

    // ---------------- 执行控制 ----------------

    /// <summary>
    /// 开始执行。任务按「执行通道」分组：未分配通道的走本地（主控端当前会话），
    /// 分配了通道的下发到各自的目标会话 —— **通道之间并行，通道内部仍按 order 串行**。
    ///
    /// 分组与截断全部由纯函数 <see cref="RdpChannelPlanner.Plan"/> 决定（可单测），
    /// 这里只负责把规划结果落到运行时。
    /// 日历模式下仅请求打开今日安排，不会自动启动旧队列；旧页手动启动走 <see cref="StartLegacyTasks"/>。
    /// </summary>
    public void Start()
    {
        if (CalendarModeActive)
        {
            RequestCalendarStart();
            return;
        }

        if (CalendarStoreUnavailable)
        {
            _ = DialogHelper.ShowMessageAsync("提示",
                "日历计划文件无法读取，已暂停自动执行。请修复后在「编排」重新保存日历计划；如确需运行旧版队列，请到「旧版任务」手动启动。");
            return;
        }

        StartLegacyTasks();
    }

    /// <summary>
    /// 明确从旧版页面手动启动原有任务队列。日历模式开启时仍保留此入口，
    /// 与日历定时共用现有运行互斥和停止流程。
    /// </summary>
    public void StartLegacyTasks()
    {
        if (IsRunning || ScriptTransferGate.BlocksStart)
        {
            return;
        }

        SaveConfig();

        var plan = RdpChannelPlanner.Plan(
            Tasks, Config.Rdp.Channels, RdpSettings.Enabled, localEnabled: Config.LocalExecutionEnabled);

        if (plan.IsEmpty)
        {
            _ = DialogHelper.ShowMessageAsync("提示", "当前没有启用的任务。");
            return;
        }

        if (!HasUsableTaskConfig())
        {
            _ = DialogHelper.ShowMessageAsync("提示", "还没有设置可执行的脚本配置。");
            return;
        }

        _ = StartWithChannelAgentsAsync(plan);
    }

    public (ChannelRunAction Action, bool CanAct, bool ShowStop, bool CanStop) GetChannelRunControls(string id)
    {
        var session = ActiveRunForScope(id);
        if (session is null)
        {
            var canStart = !_runAbortRequested || !IsRunning;
            canStart &= id.Length == 0 ? Config.LocalExecutionEnabled : RdpSettings.Enabled;
            return (ChannelRunAction.Start, canStart, false, false);
        }
        if (session.StopBeforeCommand || (session.StopPending && !session.StopGiveUp))
            return (ChannelRunAction.Stopping, false, false, false);
        if (session.IsRemote && !session.HasCommand)
            return (ChannelRunAction.Starting, false, true, true);
        var canPause = session.IsRemote
            ? session.Gateway is AgentSessionGateway { SupportsPause: true }
            : _runner is not null;
        return (session.PausedByController ? ChannelRunAction.Resume : ChannelRunAction.Pause, canPause, true, true);
    }

    internal bool CanActivateWindow(string id) => _pendingScriptStarts == 0 && ActiveRunForScope(id) is null;

    private RdpChannelSession? ActiveRunForScope(string id) => _sessions.FirstOrDefault(session =>
        !session.CompletionReported && string.Equals(session.ChannelId, id, StringComparison.OrdinalIgnoreCase));

    public async Task StartScopeAsync(string id)
    {
        if (ScriptTransferGate.BlocksStart) return;
        if (ActiveRunForScope(id) is not null || (IsRunning && _runAbortRequested)) return;
        if (id.Length != 0 && !RdpSettings.Enabled) return;

        SaveConfig();
        var tasks = Tasks.Where(task => string.Equals(TaskScopePlanner.NormalizeId(task.ChannelId), id,
            StringComparison.OrdinalIgnoreCase));
        if (id.Length == 0 && !RdpSettings.Enabled) tasks = Tasks;
        var plan = RdpChannelPlanner.Plan(tasks, Config.Rdp.Channels, RdpSettings.Enabled,
            localEnabled: Config.LocalExecutionEnabled);
        foreach (var skipped in plan.Skipped) AppendLog("⚠ " + skipped.Describe());
        var remote = plan.ToLaunch.FirstOrDefault();
        var runTasks = remote?.Tasks ?? plan.LocalTasks;
        if (runTasks.Count == 0)
        {
            await DialogHelper.ShowMessageAsync("提示", "此通道没有可执行的任务。");
            return;
        }
        if (remote is not null && TaskCompatibilityGuard.FirstEnabledIssue(runTasks) is { } blocked)
        {
            LogCompatibilityRejection("channel-scope", blocked);
            await DialogHelper.ShowMessageAsync("任务无法执行", blocked.Reason);
            return;
        }
        if (remote is not null)
        {
            var active = _sessions.Where(session => session.IsRemote && !session.CompletionReported).ToList();
            var target = GetAgentTarget(remote.Channel);
            if (active.Count >= RdpNativeLimits.MaxSessions || active.Any(session =>
                session.Channel!.AgentPort == target.AgentPort &&
                string.Equals(RdpTargets.Normalize(session.Channel!.Host), RdpTargets.Normalize(remote.Channel.Host),
                    StringComparison.OrdinalIgnoreCase)))
            {
                await DialogHelper.ShowMessageAsync("无法开始", "已达到并发上限，或该目标代理正在执行其他通道的任务。");
                return;
            }
            if (!ValidateChannel(remote.Channel, runTasks)) return;
        }

        if (!IsRunning)
        {
            ResetSessions(plan);
            BeginRunBatch();
        }
        else
        {
            var previous = _sessions.FindIndex(session => string.Equals(session.ChannelId, id,
                StringComparison.OrdinalIgnoreCase));
            var next = CreateRunSession(remote?.Channel, runTasks.Count);
            if (previous >= 0)
            {
                var replaceActive = ReferenceEquals(_activeSession, _sessions[previous]);
                _sessions[previous] = next;
                if (replaceActive) ActiveSession = next;
            }
            else _sessions.Add(next);
            RaiseSessionsChanged();
        }

        var run = ActiveRunForScope(id)!;
        if (!_runObserver.Register(_runBatch, run, "scope"))
        {
            FailureLog.Write("run.scope-registration-rejected", correlation: _runBatch.Id);
            return;
        }
        RunCompletionStep("run.set-running", _runBatch.Id, () => IsRunning = true);
        RunCompletionStep("run.publish-start", _runBatch.Id, RaisePanelChanged);
        if (remote is null)
        {
            _runTaskErrorCount = 0;
            StartLocalRun(run, runTasks);
            return;
        }

        var batchId = _runBatch.Id;
        try
        {
            run.SetStatusText("正在检查通道代理…");
            MirrorSessionIfActive(run);
            if (!await EnsureChannelAgentsAsync(new[] { remote.Channel }) || run.StopBeforeCommand)
            {
                await FinishStartupOnUiAsync(run, run.StopBeforeCommand ? "已停止" : "通道代理未就绪", batchId, commandId: null);
                return;
            }
            await RunChannelsAsync(plan.ToLaunch, prevalidated: true);
        }
        catch (Exception error)
        {
            FailureLog.Write("run.scope-start", error, batchId);
            await FinishStartupOnUiAsync(run, "通道启动失败", batchId, commandId: null);
        }
    }

    public void ToggleScopePause(string id)
    {
        var run = ActiveRunForScope(id);
        if (run is null || run.StopBeforeCommand || run.StopPending) return;
        var paused = !run.PausedByController;
        if (!run.IsRemote && _runner is not null)
        {
            if (paused) _runner.RequestPause();
            else _runner.RequestResume();
        }
        else if (run.CommandId is not { } commandId || run.Gateway is not AgentSessionGateway gateway
                 || !gateway.WritePause(commandId, paused))
        {
            AppendChannelLog(run, "暂停或继续请求发送失败，请检查通道代理是否在线且已更新。");
            return;
        }
        run.PausedByController = paused;
        InterruptStallPreview(run);
        RaisePanelChanged();
    }

    public void StopScope(string id, bool stopScriptOnly = false)
    {
        var run = ActiveRunForScope(id);
        if (run is null) return;
        _runObserver.Stop(run.InstanceId, stopScriptOnly);
        RequestScopeStop(run, stopScriptOnly);
        RaisePanelChanged();
    }

    private void RequestScopeStop(RdpChannelSession run, bool stopScriptOnly = false)
    {
        var batch = _runBatch;
        batch.RequestScopeStop(run, stopScriptOnly,
            () => ObserveDispatchFact(run, DispatchFactKind.StopRequested),
            () => _runner?.RequestStop(),
            () => AppendChannelLog(run, "停止请求发送失败，请检查通道代理连接后重试。"));
    }

    // 批次号只用于诊断。预检（含 MCP 追加通道）尚未预留命令，不能用它绑定派发尝试。
    private async Task FinishStartupOnUiAsync(RdpChannelSession session, string status, string correlation,
        string? commandId = null)
    {
        try { await RunOnUiThreadAsync(() => FinishScopeStartup(session, status, correlation, commandId), correlation); }
        catch (Exception error) { FailureLog.Write("run.publish-startup-failure", error, correlation); }
    }

    private void FinishScopeStartup(RdpChannelSession session, string status, string correlation, string? commandId)
    {
        var stopped = status == "已停止";
        if (session.IsRemote)
            RunCompletionStep("dispatch.readonly-preparation", correlation,
                () => ObservePreparationFailureIfUnsent(session, status, commandId, stopped));
        FinishRunPart(session, new RunPartResult(session.DisplayName, session.IsRemote, !stopped, status, [status], stopped),
            correlation, () =>
            {
                session.UpdateLocal(phase: stopped ? "stopped" : "error", statusText: status);
                if (!session.IsRemote) StatusText = status;
                MirrorSessionIfActive(session);
            });
    }

    /// <summary>准备阶段失败只记录一次，进入可能写出区域后保留未知送达语义。</summary>
    private void ObservePreparationFailureIfUnsent(RdpChannelSession session, string status, string? commandId, bool stopped)
    {
        if (!_runBatch.IsPending(session)) return;
        var observed = _runBatch.ObservedAttempt(session);
        if (observed is null || observed.Settled || observed.Delivery is
            DispatchDeliveryEvidence.MayHaveBeenWritten or
            DispatchDeliveryEvidence.Unknown or
            DispatchDeliveryEvidence.Accepted or
            DispatchDeliveryEvidence.Rejected)
            return;

        ObserveDispatchFact(session, DispatchFactKind.PreparationFailed,
            result: stopped ? DispatchExecutionResult.Stopped : DispatchExecutionResult.Failed,
            failureStage: status, commandId: commandId ?? string.Empty);
    }

    private int _pendingScriptStarts;
    private async Task StartWithChannelAgentsAsync(ExecutionPlan plan)
    {
        if (FirstRemoteCompatibilityIssue(plan) is { } blocked)
        {
            LogCompatibilityRejection("channel-batch", blocked);
            _ = DialogHelper.ShowMessageAsync("任务无法执行", blocked.Reason);
            return;
        }
        _pendingScriptStarts++;
        try
        {
            if (!await EnsureChannelAgentsAsync(plan.ToLaunch.Select(entry => entry.Channel))) return;
            await RunOnUiThreadAsync(() =>
            {
                if (!IsRunning && !ScriptTransferGate.BlocksStart) StartCore(plan);
            });
        }
        finally { _pendingScriptStarts--; }
    }

    private AgentStartGate.Target GetAgentTarget(RdpChannel channel)
    {
        var isSettings = string.Equals(channel.Id, SettingsChannelId, StringComparison.Ordinal);
        var configured = isSettings ? Config.Rdp.Channels.FirstOrDefault(candidate =>
            candidate.AgentPort == channel.AgentPort
            && string.Equals(candidate.User, channel.User, StringComparison.OrdinalIgnoreCase)
            && string.Equals(RdpTargets.Normalize(candidate.Host), RdpTargets.Normalize(channel.Host),
                StringComparison.OrdinalIgnoreCase)) : null;
        var taskId = configured?.Id ?? (isSettings ? RdpChannel.LegacyDefaultId : channel.Id);
        return new AgentStartGate.Target(channel.DisplayName, channel.Host, channel.User, taskId,
            channel.AgentPort, channel.BridgePath, isSettings && configured is null);
    }

    private async Task<bool> EnsureChannelAgentsAsync(IEnumerable<RdpChannel> channels, bool allowInteractiveRepair = true)
    {
        var selected = channels.ToArray();
        if (selected.Length == 0) return true;

        await _channelAgentPreflight.WaitAsync();
        try
        {
            AgentStartGate.Target[] targets = Array.Empty<AgentStartGate.Target>();
            await RunOnUiThreadAsync(() =>
            {
                targets = selected.Select(GetAgentTarget).Distinct().ToArray();
            });

            var repairMessage = string.Empty;
            while (true)
            {
                var checks = await Task.WhenAll(targets.Select(CheckChannelAgentAsync));
                var gaps = checks.Where(check => !check.Ready).ToArray();
                if (gaps.Length == 0)
                {
                    var sameTargets = false;
                    await RunOnUiThreadAsync(() =>
                    {
                        sameTargets = targets.SequenceEqual(selected.Select(GetAgentTarget).Distinct());
                        if (!sameTargets)
                        {
                            FailureLog.Write("agent-preflight.configuration-changed", code: targets.Length, level: FailureLog.Level.Warning);
                            AppendLog("[会话代理] 检查期间通道配置已变更，请重新发起操作。");
                        }
                    });
                    return sameTargets;
                }

                // MCP calls must never open the repair dialog or start a machine-wide repair.
                // The client can inspect the exact scope via yomori_channel_agent first.
                if (!allowInteractiveRepair) return false;

                var localGaps = gaps.Any(check => check.IsLocal);
                var body = string.Join("\n", gaps.Select(check =>
                    $"{check.Channel.Name}（{check.Channel.Host} / {check.Channel.User}）\n"
                    + string.Join("；", new[] { check.DeploymentIssue, check.AutoStartIssue }
                        .Where(issue => issue is not null))));
                if (gaps.Any(check => !check.IsLocal))
                {
                    body += "\n\n请在目标机部署会话代理并开启登录自启，同时确认主控有权读取目标机的计划任务和代理文件，再点「重新检查」。";
                }
                if (repairMessage.Length > 0) body += "\n\n上次修复结果\n" + repairMessage;

                Task<ContentDialogResult> prompt = Task.FromResult(ContentDialogResult.None);
                await RunOnUiThreadAsync(() =>
                {
                    prompt = DialogHelper.ShowMessageAsync("通道代理未就绪", body, "取消",
                        primaryText: localGaps ? "修复" : "重新检查",
                        secondaryText: localGaps ? "重新检查" : null);
                });
                var answer = await prompt;
                if (answer == ContentDialogResult.None) return false;
                if (answer == ContentDialogResult.Primary && localGaps)
                {
                    repairMessage = await Task.Run(() => AgentStartGate.RepairLocal(gaps));
                    await RunOnUiThreadAsync(() => AppendLog($"[会话代理] {Flatten(repairMessage)}"));
                }
            }
        }
        catch (Exception ex)
        {
            FailureLog.Write("agent-preflight.run", ex);
            EnqueueUi(() => AppendLog($"[会话代理] 检查或修复失败：{ex.Message}"), operation: "report-agent-repair-failure");
            return false;
        }
        finally
        {
            _channelAgentPreflight.Release();
        }
    }

    private static async Task<AgentStartGate.Check> CheckChannelAgentAsync(AgentStartGate.Target target)
    {
        var probe = Task.Run(() => AgentStartGate.CheckTarget(target));
        try
        {
            return await probe.WaitAsync(TimeSpan.FromSeconds(20));
        }
        catch (TimeoutException error)
        {
            FailureLog.Write("agent-preflight.timeout", error, target.TaskChannelId, code: target.AgentPort);
            _ = probe.ContinueWith(task => FailureLog.Write("agent-preflight.failed-after-timeout", task.Exception,
                    target.TaskChannelId, code: target.AgentPort), CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return new AgentStartGate.Check(target, RdpTargets.IsLocal(RdpTargets.Normalize(target.Host)),
                "代理部署检查超时", "无法核验登录自启计划");
        }
        catch (Exception error)
        {
            FailureLog.Write("agent-preflight.probe", error, target.TaskChannelId, code: target.AgentPort);
            throw;
        }
    }

    /// <summary>检查目标通道的代理之后，在 UI 线程开始执行。</summary>
    private void StartCore(ExecutionPlan plan, ChannelLaunchPolicy policy = ChannelLaunchPolicy.Normal,
        IReadOnlyDictionary<string, CalendarLaunchContext>? contexts = null)
    {
        // 没启动的任务必须说明原因（通道停用 / 没配账户 / 超并发上限 / 引用了不存在的通道）。
        // 静默丢掉最糟 —— 用户会以为它们在跑。
        foreach (var skipped in plan.Skipped)
        {
            AppendLog("⚠ " + skipped.Describe());
        }

        // 并发上限单独再点一次名：这是唯一一种"看起来该跑、其实没跑"的截断，
        // 而且用户自己就能解决（合并通道 / 分两轮）。其余原因多半是配置笔误，上面那行已经说明白了。
        var overflow = plan.Skipped.Where(s => s.Reason.Contains("并发上限")).ToList();
        if (overflow.Count > 0)
        {
            var names = string.Join("、", overflow.Select(s => s.Channel?.DisplayName ?? "未命名通道"));
            AppendLog(
                $"⚠ 并发上限 {RdpNativeLimits.MaxSessions}：本轮有 {overflow.Count} 条通道被截断（{names}），" +
                "它们的任务这一轮不会执行 —— 想全跑就分两轮，或把任务合并到排在前面的通道。");
        }

        ResetSessions(plan);

        BeginRunBatch();
        foreach (var session in _sessions) _runObserver.Register(_runBatch, session, "legacy");

        if (_runBatch.PendingCount == 0)
        {
            _ = DialogHelper.ShowMessageAsync("提示",
                "启用的任务都落在未启动的通道里（见运行日志里的原因），本轮没有可执行的任务。");
            return;
        }

        RunCompletionStep("run.set-running", _runBatch.Id, () => IsRunning = true);

        // 有通道被并发上限截断时弹一次说明（放在"本轮还有任务要跑"之后，免得和空任务提示叠两个窗）
        if (overflow.Count > 0)
        {
            _ = DialogHelper.ShowMessageAsync("并发上限",
                $"同时最多并行 {RdpNativeLimits.MaxSessions} 条会话通道，本轮有 {overflow.Count} 条被截断：\n\n" +
                string.Join("\n", overflow.Select(s => "· " + s.Describe())) +
                "\n\n被截断通道里的任务本轮不会执行。可以让这些通道分两轮跑，或把任务合并到排在前面的通道。");
        }

        if (LocalGroup is { } local) StartLocalRun(local, plan.LocalTasks);

        if (plan.ToLaunch.Count > 0)
        {
            AppendLog(
                $"本轮启动 {plan.ToLaunch.Count} 条会话通道并行执行：" +
                string.Join("、", plan.ToLaunch.Select(p => p.Channel.DisplayName)) + "。");

            _ = RunChannelsAsync(plan.ToLaunch, prevalidated: false, policy: policy, contexts: contexts);
        }

        RaisePanelChanged();
    }

    /// <summary>
    /// 按本轮规划重建会话列表：本地执行组（若有本地任务）+ 每条要启动的通道。
    /// 上一轮的会话整体丢弃（菜单项与"已结束"状态在 M4 里按通道保留）。
    /// </summary>
    private void BeginRunBatch()
    {
        CancelCalendarDispatchConvergence("dispatch.calendar-convergence-reset", _runBatch.Id);
        var exitTimer = _runExitTimer;
        _runExitTimer = null;
        if (exitTimer is not null) RunCompletionStep("run.cancel-previous-auto-exit", _runBatch.Id, exitTimer.Stop);
        ResetRunSummaryState();
        var startedAt = DateTimeOffset.Now;
        _runObserver.Release(_runBatch.Id);
        _runBatch = new RunBatch { StartedAt = startedAt };
    }

    private RdpChannelSession CreateRunSession(RdpChannel? channel, int total)
    {
        var session = new RdpChannelSession(channel, GatewayFor(channel));
        session.SetEventLineLimit(Config.EventLineLimit);
        session.BeginLocal(total);
        return session;
    }

    private void ResetSessions(ExecutionPlan plan)
    {
        _sessions.Clear();

        if (plan.LocalTasks.Count > 0)
        {
            _sessions.Add(CreateRunSession(null, plan.LocalTasks.Count));
        }

        foreach (var entry in plan.ToLaunch)
        {
            _sessions.Add(CreateRunSession(entry.Channel, entry.Tasks.Count));
        }

        // 界面默认展示第一条远程通道（没有就展示本地组）
        _activeSession = _sessions.FirstOrDefault(s => s.IsRemote) ?? _sessions.FirstOrDefault();
        OnPropertyChanged(nameof(ActiveSession));
        OnPropertyChanged(nameof(ActiveChannelName));
        OnPropertyChanged(nameof(RdpEvents));
        OnPropertyChanged(nameof(RdpExternalLogs));
        RaiseSessionsChanged();
        MirrorActiveSession();
    }

    /// <summary>
    /// 本地执行组：跑在主控端当前会话里。与改造前完全一致，只是任务集合来自规划结果
    /// （只含 channel_id 为空的那批）。
    /// </summary>
    private void StartLocalRun(RdpChannelSession session, IReadOnlyList<TaskConfig> tasks)
    {
        var batch = _runBatch;
        var batchId = batch.Id;
        if (!batch.TryReserveLaunch(session, commandId: null))
        {
            if (ReferenceEquals(batch, _runBatch) && batch.IsPending(session) && !batch.IsLaunchReserved(session))
                FinishScopeStartup(session, "本地执行启动失败", batchId, commandId: null);
            return;
        }
        if (batch.TakeWriteDirective(session, commandId: null) is not { Kind: RunDirectiveKind.WriteCommand })
        {
            if (ReferenceEquals(batch, _runBatch) && batch.IsPending(session))
                FinishScopeStartup(session, session.StopBeforeCommand ? "已停止" : "本地执行启动失败", batchId, commandId: null);
            return;
        }
        try { StartLocalRunCore(session, tasks, batchId); }
        catch (Exception error)
        {
            FailureLog.Write("run.start-local", error, batchId);
            _runner = null;
            _runTask = null;
            FinishScopeStartup(session, "本地执行启动失败", batchId, commandId: null);
        }
    }

    private bool UseModelForLogErrorScreenshots => Config.UseTaskLogModel && Config.UseTaskLogModelForErrors;

    private void StartLocalRunCore(RdpChannelSession session, IReadOnlyList<TaskConfig> tasks, string batchId)
    {
        StatusText = "启动确认中";
        CurrentTaskName = "-";
        ElapsedText = "00:00";
        ProgressText = $"0 / {tasks.Count}";

        // 同一份进度也记进本地执行组：面板 / 主页概览 / 整轮汇总都从会话里读
        session.UpdateLocal(
            phase: "running",
            statusText: "启动确认中",
            progress: 0,
            total: tasks.Count,
            currentTask: "-",
            elapsedSeconds: 0);
        RaisePanelChanged();

        var snapshots = RunHostActions.FreezeLocalQueue(tasks);
        var enableLogErrorScreenshot = Config.EnableLogErrorScreenshot;
        var captureModelErrors = UseModelForLogErrorScreenshots;
        if (enableLogErrorScreenshot && captureModelErrors && snapshots.Any(task => task.ExternalLogActive) && !TaskLogModel.Enabled)
            AppendLog("[本地执行] GPU 日志模型当前不可用，日志摘要与模型异常详情暂不可用；原始日志规则仍会触发报错截图。");

        var runner = new ScriptRunner(
            snapshots,
            Config.ShutdownAfterDone,
            Config.ShutdownDelaySeconds,
            _logger,
            _statsManager,
            Config.EnableTimeoutScreenshot,
            enableLogErrorScreenshot: enableLogErrorScreenshot, captureModelErrors: captureModelErrors, correlation: batchId);

        _runner = runner;
        runner.Logged += OnRunnerLogged;
        runner.StatusChanged += OnRunnerStatus;
        runner.ProgressChanged += OnRunnerProgress;
        runner.TaskStarted += OnRunnerTaskStarted;
        runner.TaskCompleted += OnRunnerTaskCompleted;
        runner.ElapsedChanged += OnRunnerElapsed;
        runner.TaskLaunchSucceeded += OnRunnerTaskLaunchSucceeded;
        runner.TaskScreenshotSaved += (_, _) => RefreshOpenStatsPage(batchId);
        runner.TaskError += OnRunnerTaskError;
        runner.ShutdownPrompt += OnRunnerShutdownPrompt;
        runner.Finished += OnRunnerFinished;

        // 外部脚本实时日志（本地执行路径）：远程通道使用独立 live-log 流，
        // 本地没有桥，所以在这里直接写入独立日志集合 + 落进归档文件。
        // 同样是**全部保留**，滚动窗口由事件列表自己维护。
        runner.TaskExternalLogLineRead += (_, item) => OnExternalLogLine(session, item);

        _runTask = runner.RunAsync();
        _ = ObserveLocalRunnerAsync(_runTask, runner, session, batchId);
    }

    private async Task ObserveLocalRunnerAsync(Task run, ScriptRunner runner, RdpChannelSession session, string batchId)
    {
        try { await run.ConfigureAwait(false); }
        catch (Exception error)
        {
            FailureLog.Write("run.local-execution-task", error, batchId);
            try
            {
                await RunOnUiThreadAsync(() =>
                {
                    if (!ReferenceEquals(_runner, runner) || !_runBatch.IsPending(session)) return;
                    _runner = null;
                    _runTask = null;
                    FinishScopeStartup(session, "本地执行异常退出", batchId, commandId: null);
                }, batchId);
            }
            catch (Exception dispatchError) { FailureLog.Write("run.report-local-fault", dispatchError, batchId); }
        }
    }

    /// <summary>
    /// 各通道并行启动 —— 互不等待（各自去等自己的会话与代理上线），
    /// 所以慢的通道不会拖住快的通道。
    /// </summary>
    private async Task RunChannelsAsync(IReadOnlyList<ChannelPlan> plans, bool prevalidated = false,
        ChannelLaunchPolicy policy = ChannelLaunchPolicy.Normal, IReadOnlyDictionary<string, CalendarLaunchContext>? contexts = null)
    {
        var batch = _runBatch;
        var jobs = new List<Task>();
        var localChannels = 0;

        Interlocked.Increment(ref _channelRunDepth);
        try
        {
            await RunOnUiThreadAsync(() =>
            {
                if (!ReferenceEquals(batch, _runBatch)) return;
                RunCompletionStep("run.schedule-uu-fix", batch.Id, () => NotifyUuFixRelevantAction("开始执行任务"));
                var pollingReady = RunCompletionStep("dispatch.start-polling", batch.Id, StartRdpPolling);
                foreach (var entry in plans)
                {
                    var session = _sessions.FirstOrDefault(s =>
                        s.IsRemote && string.Equals(s.ChannelId, entry.Channel.Id, StringComparison.OrdinalIgnoreCase));
                    if (session is null)
                    {
                        FailureLog.Write("dispatch.planned-session-missing", correlation: entry.Channel.Id);
                        continue;
                    }
                    if (!batch.IsPending(session)) continue;

                    try
                    {
                        if (!pollingReady)
                        {
                            FinishScopeStartup(session, "无法启动通道状态轮询", batch.Id, commandId: null);
                            continue;
                        }
                        CalendarLaunchContext? calendar = null;
                        if (contexts is not null) contexts.TryGetValue(entry.Channel.Id, out calendar);
                        var calendarIssue = calendar is null
                            ? (policy == ChannelLaunchPolicy.CalendarConnect ? "缺少日历派发占用" : null)
                            : (!BindCalendarSession(session, calendar, batch.Id) ||
                               !CalendarSessionOwnedBy(session, calendar, batch.Id))
                                ? "日历会话归属已变化"
                                : null;
                        if (calendarIssue is not null)
                        {
                            if (calendar is not null)
                            {
                                FailureLog.Write("dispatch.calendar-session-binding-rejected", correlation: entry.Channel.Id,
                                    level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                                if (!ConvergeCalendarDispatchFailure(session, calendar, batch.Id) &&
                                    HasCalendarConvergenceRetry(calendar))
                                {
                                    QueueCalendarDispatchConvergenceRetry(session, calendar, batch.Id, calendarIssue);
                                    continue;
                                }
                            }
                            FinishScopeStartup(session, calendarIssue, batch.Id, commandId: null);
                            continue;
                        }
                        if (!prevalidated && policy != ChannelLaunchPolicy.CalendarConnect && !ValidateChannel(entry.Channel, entry.Tasks))
                        {
                            FailureLog.Write("dispatch.channel-validation-rejected", correlation: entry.Channel.Id);
                            FinishScopeStartup(session, "通道预检未通过", batch.Id, commandId: null);
                            continue;
                        }

                        if (RdpTargets.IsLocal(entry.Channel.Host)) localChannels++;
                        jobs.Add(RunChannelAsync(session, entry.Tasks, policy, calendar));
                    }
                    catch (Exception error)
                    {
                        FailureLog.Write("dispatch.start-channel-job", error, entry.Channel.Id);
                        FinishScopeStartup(session, "通道准备失败", batch.Id, commandId: null);
                    }
                }
            }, batch.Id, "start-channel-jobs");

            if (jobs.Count > 0)
            {
                await Task.WhenAll(jobs);
            }
        }
        catch (Exception error) { FailureLog.Write("dispatch.run-channel-jobs", error, batch.Id); }
        finally
        {
            Interlocked.Decrement(ref _channelRunDepth);
        }

        // 批次收敛点：所有通道的准备流程都已返回（连接成功/失败/超时都算），
        // 此时合并成一次切回，而不是每条通道各切一次。
        await TriggerControllerSessionReturnAsync("任务启动", localChannels > 0);
    }

    /// <summary>
    /// 报告一次「可能改变控制台归属」的操作（开始执行、连接通道、连接全部、内嵌连上…）。
    ///
    /// <para>不直接执行修复：交给调度器按 18/30 秒规则合并。开关关闭时这里是空操作。</para>
    /// </summary>
    public void NotifyUuFixRelevantAction(string source)
    {
        if (!RdpSettings.UuSessionFixEnabled)
        {
            return;
        }

        _uuFixScheduler.Notify(source);
    }

    /// <summary>关闭 UU 修复开关：取消尚未开始的等待。</summary>
    public void CancelUuFixSchedule() => _uuFixScheduler.Cancel();

    /// <summary>退出时永久停止连接后的工作集回收。</summary>
    internal void DisposeWorkingSetTrim() => _workingSetTrimScheduler.Dispose();

    /// <summary>
    /// 请求一次「把控制台切回主控会话」。调用点必须是连接批次收敛之后，
    /// 不能放进原生 Connected 回调或批量按钮的循环体里。
    ///
    /// <para>失败只记录，不改写任务本身的结果：连接与任务成功与否，
    /// 与「当前桌面归属」是两件事，混在一起会让排障失去判断依据。</para>
    /// </summary>
    private async Task TriggerControllerSessionReturnAsync(string source, bool hasLocalChannel)
    {
        if (!hasLocalChannel || !RdpSettings.AutoReturnToControllerSession)
        {
            return;
        }

        var correlation = Guid.NewGuid().ToString("N")[..12];
        try
        {
            var result = await _controllerSessionReturn
                .RequestAsync(source, enabled: true, hasLocalChannel: true, CancellationToken.None, correlation)
                .ConfigureAwait(false);
            Publish(DescribeControllerSessionReturn(result), result);
        }
        catch (Exception ex)
        {
            FailureLog.Write("controller-return.request", ex, correlation);
            Publish("[切回] 请求异常。", null);
        }

        void Publish(string message, ControllerSessionReturnResult? result)
        {
            try
            {
                if (_dispatcher.HasThreadAccess) Apply();
                else if (!_dispatcher.TryEnqueue(Apply)) FailureLog.Write("controller-return.enqueue-result", correlation: correlation);
            }
            catch (Exception error) { FailureLog.Write("controller-return.enqueue-result", error, correlation); }

            void Apply()
            {
                try
                {
                    AppendLog($"{message} 诊断编号 {correlation}。");
                    if (result is { Outcome: ControllerSessionReturnOutcome.Succeeded })
                        RdpStatusText = $"已切回主控会话（会话 {result.ControllerSessionId}）";
                }
                catch (Exception error) { FailureLog.Write("controller-return.publish-result", error, correlation); }
            }
        }
    }

    private static string DescribeControllerSessionReturn(ControllerSessionReturnResult result) =>
        result.Outcome switch
        {
            ControllerSessionReturnOutcome.Succeeded =>
                $"[切回] {result.Source}：控制台已从会话 {result.ConsoleSessionIdBefore} 切回主控会话 {result.ControllerSessionId}。",
            ControllerSessionReturnOutcome.AlreadyConsole =>
                $"[切回] {result.Source}：主控已在控制台上，无需切换。",
            ControllerSessionReturnOutcome.Busy =>
                "[切回] 已有一次切回在执行，本次请求已合并。",
            ControllerSessionReturnOutcome.Cancelled =>
                "[切回] 请求在提交前被取消（停止或退出）。",
            ControllerSessionReturnOutcome.QueryFailed =>
                "[切回] 未能确认会话归属，未执行命令：" + result.Detail,
            ControllerSessionReturnOutcome.Timeout =>
                "[切回] " + result.Detail,
            ControllerSessionReturnOutcome.CommandFailed =>
                "[切回] 切换失败：" + result.Detail,
            ControllerSessionReturnOutcome.VerifyFailed =>
                "[切回] 命令已执行但未确认切回：" + result.Detail,
            _ => "[切回] " + result.Detail,
        };

    public void Pause()
    {
        if (LocalGroup is { PausedByController: false }) ToggleScopePause(TaskScopePlanner.LocalScopeId);
    }

    public void Resume()
    {
        if (LocalGroup is { PausedByController: true }) ToggleScopePause(TaskScopePlanner.LocalScopeId);
    }

    /// <summary>
    /// 停止执行。界面上只有这一个停止入口（原「紧急停止全部」已合并进来）。
    ///
    /// <para>注意「停止」的语义是**中止本轮并做全量收尾**，不是"跑完当前任务"：
    /// 队列立即停，后续任务一个都不执行；收尾范围取全部任务配置（见
    /// <c>ScriptRunner.RequestStop</c> 的说明）。</para>
    /// </summary>
    public void Stop(bool stopScriptOnly = false)
    {
        // 先置中止标志：还没下发指令的通道可能正卡在「连接前等待」里，
        // 它们没有任何 runner / stop.json 可通知，只能靠这个标志醒过来。
        _runBatch.RequestAbort();
        CancelCalendarDispatchConvergence("dispatch.calendar-convergence-stop", _runBatch.Id);
        _runObserver.Stop(_runBatch.Id, stopScriptOnly);

        // 停止时先作废尚未提交的切回请求：用户要的是「停下」，不是把桌面再抢一次。
        _controllerSessionReturn.CancelPending();
        foreach (var run in _sessions.ToList()) RequestScopeStop(run, stopScriptOnly);
        RaisePanelChanged();
    }

    /// <summary>程序退出前调用：抑制尚未提交的切回，避免退出流程与会话切换抢时序。</summary>
    public void SuppressControllerSessionReturn() => _controllerSessionReturn.CancelPending();

    public async Task CancelShutdownAsync()
    {
        var result = await ShutdownService.CancelAsync();
        AppendLog(result.Ok ? "Windows 已取消计划关机。"
            : $"无法确认已取消关机（退出码 {result.ExitCode}）：{result.Detail}");
    }

    // ---------------- 执行器回调（均在 UI 线程执行） ----------------

    // 后台回调可能已经排队，此处在真正修改 UI 时重新核对 runner 与批次。
    // 旧运行的已落盘日志仍在归档，但不会再改变新会话状态或错误计数。
    private void PostLocalRunner(object? sender, Action action)
    {
        var batch = _runBatch;
        Post(() =>
        {
            if (!ReferenceEquals(batch, _runBatch) || !ReferenceEquals(_runner, sender) ||
                LocalGroup is not { } session || !batch.IsPending(session)) return;
            action();
        }, batch.Id);
    }

    private void OnRunnerLogged(object? sender, string line) => PostLocalRunner(sender, () => AppendLogLine(line));

    private void OnRunnerStatus(object? sender, string status) => PostLocalRunner(sender, () =>
    {
        StatusText = status;
        LocalGroup?.UpdateLocal(statusText: status, phase: LocalPhaseFor(status));
        RaisePanelChanged();
    });

    private void OnRunnerProgress(object? sender, (int Current, int Total) progress) => PostLocalRunner(sender, () =>
    {
        ProgressText = $"{progress.Current} / {progress.Total}";
        LocalGroup?.UpdateLocal(progress: progress.Current, total: progress.Total);
        RaisePanelChanged();
    });

    private void OnRunnerTaskStarted(object? sender, (string Name, int Index, int Total) info) => PostLocalRunner(sender, () =>
    {
        CurrentTaskName = info.Name;
        ElapsedText = "00:00";
        ProgressText = $"{info.Index} / {info.Total}";
        LocalGroup?.UpdateLocal(
            currentTask: info.Name,
            progress: info.Index,
            total: info.Total,
            elapsedSeconds: 0);
        RaisePanelChanged();
    });

    private void OnRunnerElapsed(object? sender, int seconds) => PostLocalRunner(sender, () =>
    {
        ElapsedText = FormatHelper.FormatSeconds(seconds);
        LocalGroup?.UpdateLocal(elapsedSeconds: seconds);
        RaisePanelChanged();
    });

    private void OnRunnerTaskLaunchSucceeded(object? sender, string taskName) => PostLocalRunner(sender, () =>
    {
        StatusText = "运行中";
        LocalGroup?.UpdateLocal(statusText: "运行中", phase: "running");
        RaisePanelChanged();
    });

    private void OnRunnerTaskError(object? sender, string message) => PostLocalRunner(sender, () => _runTaskErrorCount++);

    private async void OnRunnerShutdownPrompt(object? sender, int delay)
    {
        var batch = _runBatch;
        // 此事件在 runner 线程触发。已退休的 runner 不得启动新的外部关机请求。
        if (!ReferenceEquals(Volatile.Read(ref _runner), sender)) return;
        try
        {
            var clock = Stopwatch.StartNew();
            var result = await ShutdownService.ScheduleAsync(delay);
            if (!result.Ok)
            {
                AppendLog($"Windows 未确认计划关机（退出码 {result.ExitCode}）：{result.Detail}");
                return;
            }
            AppendLog($"Windows 已接受延迟关机请求（{Math.Max(1, delay)} 秒）。");
            await RunOnUiThreadAsync(() =>
            {
                if (!ReferenceEquals(batch, _runBatch)) return;
                var remaining = Math.Max(1, delay) - (int)clock.Elapsed.TotalSeconds;
                if (remaining > 0) ShutdownPromptRequested?.Invoke(this, remaining);
            });
        }
        catch (Exception error)
        {
            FailureLog.Write("shutdown.dispatch-countdown", error);
        }
    }

    private void OnRunnerFinished(object? sender, bool stoppedOrError) => PostLocalRunner(sender, () =>
    {
        if (!ReferenceEquals(_runner, sender) || LocalGroup is not { } session || !_runBatch.IsPending(session)) return;
        _runner = null;
        _runTask = null;
        var stopped = stoppedOrError && (session.StopBeforeCommand || StatusText.Contains("停止"));
        var abnormal = stoppedOrError && !stopped;
        var finalText = stopped ? "已停止" : abnormal ? "已完成（有异常）" : "已完成";
        var localReasons = _localAbnormalReasons.ToList();
        _localAbnormalReasons.Clear();
        var summary = stopped ? "被手动停止" : abnormal
            ? localReasons.FirstOrDefault() ?? $"发生 {Math.Max(1, _runTaskErrorCount)} 次任务异常"
            : "全部任务结束";
        FinishRunPart(session, new RunPartResult("本地执行", false, abnormal, summary, localReasons, stopped), _runBatch.Id, () =>
        {
            session.UpdateLocal(phase: stopped ? "stopped" : abnormal ? "error" : "done", statusText: finalText);
            StatusText = finalText;
        });
    });

    /// <summary>
    /// 把 <c>ScriptRunner</c> 的中文状态映射成会话字段用的 phase。
    /// 只有 <c>running</c> 算"活动"（概览卡的高亮与"当前展示通道"的判定都用它），
    /// 其余都是终态。判定顺序与 <see cref="OnRunnerStatus"/> 里原有的异常识别保持一致。
    /// </summary>
    private static string LocalPhaseFor(string status)
    {
        if (status.Contains("暂停")) return "paused";

        if (status.Contains("停止"))
        {
            return "stopped";
        }

        if (status.Contains("异常") || status.Contains("错误") || status.Contains("失败") || status.Contains("报错"))
        {
            return "error";
        }

        return status.Contains("完成") ? "done" : "running";
    }

    // ---------------- 日志 ----------------

    public void AppendLog(string message)
    {
        if (message.StartsWith('[') && message.Contains("] [diag-v1] ", StringComparison.Ordinal))
        {
            // Internal trace records are for the export, not the live UI or channel panel.
            _logger.WriteLine(message);
            return;
        }
        var line = _logger.Log(message);
        AppendLogLine(line);
    }

    /// <summary>
    /// 带通道前缀的日志：多通道并行混跑时，一眼看出这条是哪条通道的。
    /// 前缀与通道页的展示名一致（形如 <c>[通道：1 号机 · Player2]</c>）。
    /// </summary>
    public void AppendChannelLog(RdpChannelSession session, string message) =>
        AppendLog($"[通道：{session.DisplayName}] {message}");

    private void AppendLogLine(string line)
    {
        if (!_dispatcher.HasThreadAccess)
        {
            Post(() => AppendLogLine(line));
            return;
        }

        var wasHidden = _displayLogs.HasHidden;
        _displayLogs.Append(line);
        if (wasHidden != _displayLogs.HasHidden) OnPropertyChanged(nameof(DiagnosticLogHintVisibility));
    }

    /// <summary>
    /// 这一行该不该出现在「运行日志」页面上。
    ///
    /// 两类诊断行默认不显示：
    ///   · 内嵌画面的（形如 <c>[embed] D3D 渲染器初始化成功…</c>）—— 挂着画面时它每 5 秒
    ///     写一行帧到达节奏 / GFX 状态，几路画面同时跑就能把"任务跑到哪一步、哪条通道出事了"
    ///     顶出屏幕；
    ///   · 内存探针的（形如 <c>[memory] private_mb=393 working_set_mb=402 …</c>）—— 同理，
    ///     而且它比内嵌那类更密（每几秒一行，一屏全是数字）。
    /// 要看得去「设置 → 开发者」打开开发者模式。
    ///
    /// ⚠️ 只挡显示，**不挡落盘**：<see cref="FileLogger"/> 那边的日志文件始终是完整的
    /// （AppendLog 是"先写文件、再决定要不要上页面"），排障时照旧能照着时间翻。
    /// </summary>
    private bool ShouldShowLogLine(string line) =>
        Config.DeveloperMode
        || (!line.Contains(EmbedLogTag, StringComparison.OrdinalIgnoreCase)
            && !line.Contains(MemoryLogTag, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 开发者模式即时更新日志可见性，关闭内存回收立即取消当前计时。
    /// 设置页那边 <c>x:Bind</c> 改的就是这同一个 <see cref="Config"/> 实例，钩在这里最省事
    /// （也顺带覆盖了以后任何一处程序化改动）。
    /// </summary>
    private void OnConfigPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppConfig.TrimWorkingSetOnIdle) && !Config.TrimWorkingSetOnIdle)
        {
            _workingSetTrimScheduler.Cancel();
            return;
        }

        if (e.PropertyName != nameof(AppConfig.DeveloperMode))
        {
            return;
        }

        // 属性变更通知本身只能在 UI 线程发。界面上改这个开关本来就在 UI 线程，
        // 这里只是兜住将来从别处（比如配置加载）程序化赋值的可能。
        if (!_dispatcher.HasThreadAccess)
        {
            var args = e;
            Post(() => OnConfigPropertyChanged(sender, args));
            return;
        }

        _displayLogs.RefreshVisibility();
        OnPropertyChanged(nameof(DiagnosticLogHintVisibility));
    }

    public void ClearLogs() => ClearLogsWithUndo();

    internal string[] ClearLogsWithUndo()
    {
        var wasHidden = _displayLogs.HasHidden;
        var saved = _displayLogs.ClearWithUndo();
        if (wasHidden) OnPropertyChanged(nameof(DiagnosticLogHintVisibility));
        return saved;
    }

    /// <summary>撤销「清空显示」：只恢复内存中的展示行，不写磁盘。</summary>
    public void RestoreClearedLogs(IEnumerable<string> lines)
    {
        if (!_dispatcher.HasThreadAccess)
        {
            var snapshot = lines.ToArray();
            Post(() => RestoreClearedLogs(snapshot));
            return;
        }
        var wasHidden = _displayLogs.HasHidden;
        _displayLogs.Restore(lines);
        if (wasHidden != _displayLogs.HasHidden) OnPropertyChanged(nameof(DiagnosticLogHintVisibility));
    }

    // ---------------- 统计 ----------------

    internal void RefreshOpenStatsPage(string? correlation = null)
    {
        if (StatsUpdated is null) return;
        var id = correlation ?? Guid.NewGuid().ToString("N")[..12];
        try
        {
            if (_dispatcher.HasThreadAccess) RefreshIfOpen();
            else if (!_dispatcher.TryEnqueue(RefreshIfOpen))
                FailureLog.Write("runtime-stats.dispatch-refresh-rejected", correlation: id);
        }
        catch (Exception error) { FailureLog.Write("runtime-stats.dispatch-refresh", error, id); }

        void RefreshIfOpen()
        {
            try { if (StatsUpdated is not null) RefreshStats(id); }
            catch (Exception error) { FailureLog.Write("runtime-stats.start-refresh", error, id); }
        }
    }

    public void RefreshStats() => RefreshStats(Guid.NewGuid().ToString("N")[..12]);

    private void RefreshStats(string correlation)
    {
        var request = ++_statsRequestSeq;
        _ = RefreshStatsAsync(request, DateTime.Today, Config.Rdp, correlation);
    }

    private async Task RefreshStatsAsync(int request, DateTime today, RdpConfig rdp, string correlation)
    {
        // 在 UI 线程读取需求，不把页面的事件委托带到后台线程。
        var includeTimeline = StatsUpdated is not null;
        var stage = "runtime-stats.plan-sources";
        try
        {
            var (timeline, average) = await Task.Run(() =>
            {
                var sources = StatsSourcePlanner.Plan(rdp, RdpSessionService.PayloadSlotDirs());
                stage = "runtime-stats.load-timeline";
                var loadedTimeline = RuntimeStatsTimeline.LoadIfObserved(includeTimeline, _statsManager.StatsDir, sources, today, correlation);
                stage = "runtime-stats.load-summary";
                var history = _statsManager.LoadHistory(correlation).Values
                    .Concat(StatsSourcePlanner.Collect(sources, correlation).SelectMany(source => source.History.Values));
                long count = 0, total = 0;
                foreach (var item in history)
                {
                    count = checked(count + item.Count);
                    total = checked(total + item.TotalSeconds);
                }
                var averageText = count > 0 ? FormatHelper.FormatSeconds(total / count) : "00:00";
                return (loadedTimeline, averageText);
            });
            stage = "runtime-stats.publish-refresh";
            await RunOnUiThreadAsync(() =>
            {
                if (request != _statsRequestSeq) return;
                if (timeline is not null && StatsUpdated is not null)
                {
                    StatsRuns = timeline;
                    StatsThrough = today;
                    HasStatsTimeline = true;
                }
                StatsAverageText = average;
                try { OnPropertyChanged(nameof(StatsAverageText)); }
                catch (Exception error) { FailureLog.Write("runtime-stats.notify-average", error, correlation, request); }
                var observers = StatsUpdated;
                if (observers is null || timeline is null || request != _statsRequestSeq) return;
                foreach (Action observer in observers.GetInvocationList())
                {
                    try { observer(); }
                    catch (Exception error) { FailureLog.Write("runtime-stats.notify-refresh", error, correlation, request); }
                }
            }, correlation);
        }
        catch (Exception ex)
        {
            FailureLog.Write(stage, ex, correlation, request);
            if (includeTimeline)
            {
                try
                {
                    await RunOnUiThreadAsync(() =>
                    {
                        if (request == _statsRequestSeq) StatsRefreshFailed?.Invoke();
                    }, correlation);
                }
                catch (Exception notifyError) { FailureLog.Write("runtime-stats.notify-failure", notifyError, correlation, request); }
            }
            try { AppendLog($"刷新统计失败，诊断编号 {correlation}。"); }
            catch (Exception error) { FailureLog.Write("runtime-stats.refresh-log-callback", error, correlation, request); }
        }
    }

    public void OpenDirectory(string path)
    {
        var correlation = Guid.NewGuid().ToString("N")[..12];
        var stage = "app.prepare-directory";
        try
        {
            Directory.CreateDirectory(path);
            stage = "app.open-directory";
            using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            FailureLog.Write(stage, ex, correlation);
            AppendLog($"无法打开目录。诊断编号 {correlation}。");
        }
    }

    public void Navigate(string target) => RequestNavigation?.Invoke(this, target);

    private bool Post(Action action, string? correlation = null, [CallerMemberName] string operation = "post") =>
        _uiDispatch.Post(action, operation, correlation);

    private bool EnqueueUi(Action action, string? correlation = null, [CallerMemberName] string operation = "enqueue") =>
        _uiDispatch.Post(action, operation, correlation, alwaysEnqueue: true);

    /// <summary>在 UI 线程更新绑定对象，等待回调结束并向调用方传播实际异常。</summary>
    private Task RunOnUiThreadAsync(Action action, string? correlation = null, [CallerMemberName] string operation = "run-async") =>
        _uiDispatch.RunAsync(action, operation, correlation, UiThreadSyncTimeout);

    /// <summary>同步等待短暂的界面更新，超时后跳过仍在排队的回调。</summary>
    private void RunOnUiThreadSync(Action action, string? correlation = null, [CallerMemberName] string operation = "run-sync")
    {
        if (!_uiDispatch.RunSync(action, operation, correlation, UiThreadSyncTimeout))
            AppendLog("[界面] 等待界面更新超时，详细阶段见诊断日志。");
    }

    // ==================================================================
    // RDP 跨用户会话：在本机另一个 Windows 账户的会话里执行任务队列
    // ==================================================================

    private DispatcherQueueTimer? _rdpPollTimer;
    private bool _isRdpBusy;
    private string _rdpStatusText = "未连接";
    private string _rdpPhase = "idle";
    private string _rdpCurrentTask = "－";
    private int _rdpProgress;
    private int _rdpTotal;
    private int _rdpElapsedSeconds;
    private string _rdpHeartbeatText = "－";
    private bool _rdpIsStale;

    /// <summary>
    /// 本轮执行的全部通道会话（含「本地执行」组）。进度 / 指令归属 / 事件序号 / 完成收尾
    /// 都按通道独立一份 —— 原来散在这里的那套单通道字段（<c>_rdpCurrentCommandId</c>、
    /// <c>_lastRdpEventSeq</c>、<c>_rdpCompletionReported</c> …）已整体下沉进
    /// <see cref="RdpChannelSession"/>（Services/RdpChannelSession.cs）。
    ///
    /// 多通道并行时这些状态必须每通道一份：留在 VM 里就只能是全局单例，
    /// 两条通道会互相覆盖 commandId 与事件序号，完成判定也会串台。
    /// </summary>
    private readonly List<RdpChannelSession> _sessions = new();

    /// <summary>界面上正在展示的那个通道（进度卡片 / 事件列表跟着它走）。</summary>
    private RdpChannelSession? _activeSession;

    /// <summary>无活跃通道时的空事件列表（保证绑定属性不返回 null）。</summary>
    private readonly ObservableCollection<RdpTaskEvent> _emptyEvents = new();

    /// <summary>无活跃通道时的空实时日志列表（保证绑定属性不返回 null）。</summary>
    private readonly ObservableCollection<RdpLiveLog> _emptyExternalLogs = new();

    private volatile RunBatch _runBatch = new();
    // P5 首步只登记不可变运行快照和宿主事实。实际写出、轮询、结算与通知仍由本类负责。
    private readonly RunCoordinatorObserver _runObserver = new();
    private DispatcherQueueTimer? _runExitTimer;

    // 整轮的停止或异常聚合由 RunBatch 独占，界面只读已结算结果。

    /// <summary>
    /// 本轮执行的墙钟起点 / 终点（<c>default</c> = 还没跑过）。
    /// 多块并行时"耗时"必须取整个轮次 —— 单块的耗时代表不了另外几条通道。
    /// </summary>
    private DateTimeOffset _runStartedAt => _runBatch.StartedAt;
    private DateTimeOffset? _runEndedAt => _runBatch.EndedAt;

    /// <summary>上一轮是否有块异常收尾（多块结束时状态面板要显示"已完成（有异常）"）。</summary>
    private bool _lastRunAbnormal;

    /// <summary>上一轮是否有块被用户手动停止（终态显示"已停止"，不算异常）。</summary>
    private bool _lastRunStopped;

    /// <summary>
    /// 上一轮的异常原因明细（一行一条，带块标签）。状态栏显示第一条、悬浮提示与运行日志显示全部。
    ///
    /// 为什么不从各块现场取：整轮结束后各通道会被重置成 idle，
    /// 现场数据会被 1Hz 心跳覆盖 —— 收尾那一刻定下来存着，界面随时可取。
    /// </summary>
    private readonly List<string> _lastRunAbnormalReasons = new();

    /// <summary>
    /// 本轮本地执行组的异常原因（由 <c>TaskCompleted</c> 逐条攒，本地组收尾时并入整轮）。
    /// 之前这里只留了一个计数 <c>_runTaskErrorCount</c>，原因在收尾时就丢了。
    /// </summary>
    private readonly List<string> _localAbnormalReasons = new();

    /// <summary>
    /// 设置页单通道入口用的伪通道 id。配置里的通道 id 是 8 位十六进制，
    /// 双下划线开头不会与它们相撞。
    /// </summary>
    private const string SettingsChannelId = "__settings__";

    private string _rdpReadinessText = "尚未检查";
    private string _rdpSessionSummary = "－";
    private string _rdpAgentStatusText = "－";

    private RelayCommand? _deployAgentCommand;
    private RelayCommand? _removeAgentCommand;
    private AsyncRelayCommand? _connectAndRunCommand;
    private RelayCommand? _disconnectSessionCommand;
    private RelayCommand? _logoffSessionCommand;
    private RelayCommand? _refreshRdpCommand;
    private RelayCommand? _openBridgeFolderCommand;

    public RdpConfig RdpSettings => Config.Rdp;

    // ---------------- 会话通道（多通道并行） ----------------

    /// <summary>
    /// 本轮会话集合发生变化 —— 主窗口据此重建左侧菜单里的通道项。
    ///
    /// 用事件而不是直接绑 <see cref="Sessions"/>：菜单项要"插到指定位置 + 带分组标题 + 结束后保留"，
    /// 由窗口统一重建比双向同步可靠得多（也避开 NavigationView 选中态与集合变更的竞态）。
    /// </summary>
    public event EventHandler? SessionsChanged;

    /// <summary>
    /// 「左侧菜单里该列哪些通道」的输入变了 —— 主窗口据此重建「会话通道」下的子项。
    ///
    /// <para>刻意与 <see cref="SessionsChanged"/> 分开：那个说的是"本轮会话集合变了"，
    /// 只挂在它上面时，"关掉一条没在跑的通道"这种纯配置变更会悄悄漏过刷新
    /// （2026-10-30 实测：在任务执行页把通道开关关掉，左下角「会话通道」里那一条还在）。
    /// 这里只发「需要重算菜单内容」的信号，具体列谁仍由窗口按「配置 + 在跑会话」现算，
    /// 不做第二份数据源。</para>
    /// </summary>
    public event EventHandler? ChannelMenuChanged;

    private void RaiseChannelMenuChanged() => ChannelMenuChanged?.Invoke(this, EventArgs.Empty);

    // ================= 任务编排：按执行通道（docs/tasks-by-channel-plan.md） =================

    /// <summary>
    /// 左侧「执行通道」列表：本地执行（恒第一项）→ 各会话通道（配置顺序）→ 未知通道（孤儿）。
    /// 由 <see cref="TaskScopePlanner.BuildScopes"/> 从「任务 + 通道配置」现算，不做第二份数据源。
    /// </summary>
    public ObservableCollection<ChannelScope> ChannelScopes { get; } = new();

    private ChannelScope? _selectedScope;

    /// <summary>当前正在编排的通道。</summary>
    public ChannelScope? SelectedScope
    {
        get => _selectedScope;
        set
        {
            if (SetProperty(ref _selectedScope, value))
            {
                OnPropertyChanged(nameof(HasScopeSelection));
                OnPropertyChanged(nameof(ScopeOwnerText));
                OnPropertyChanged(nameof(CanAddTaskToScope));
                RefreshScopeTasks();
                if (SelectedTask is null || !ScopeTasks.Contains(SelectedTask))
                {
                    SelectedTask = ScopeTasks.FirstOrDefault();
                }
            }
        }
    }

    public bool HasScopeSelection => SelectedScope is not null;

    /// <summary>详情卡顶部那行"所属：X"。x:Bind 走不了 null 属性链，所以在 VM 里算好。</summary>
    public string ScopeOwnerText => SelectedScope is null ? "－" : SelectedScope.Name;

    public bool CanAddTaskToScope => CanEdit && SelectedScope is { CanAddTask: true };

    /// <summary>
    /// 当前通道的任务 —— 是 <see cref="Tasks"/> 的**派生视图**。
    /// 写操作一律走 <see cref="TaskScopePlanner"/>，改完调 <see cref="RefreshScopeTasks"/> 重算。
    /// </summary>
    public ObservableCollection<TaskConfig> ScopeTasks { get; } = new();

    /// <summary>通道增删改 / 任务增删 / 导入配置之后都要调一次。</summary>
    public void RefreshChannelScopes()
    {
        RefreshTaskChannelDisplay();

        var keepId = _selectedScope?.Id;

        ChannelScopes.Clear();
        foreach (var scope in TaskScopePlanner.BuildScopes(
                     Tasks, Config.Rdp.Channels, RdpSettings.Enabled, Config.LocalExecutionEnabled))
        {
            ChannelScopes.Add(scope);
        }

        // 选中项按 id 复原：集合被整体重建后旧引用已失效，直接赋旧引用会选不上
        _selectedScope = ChannelScopes.FirstOrDefault(s => string.Equals(s.Id, keepId, StringComparison.Ordinal))
                         ?? ChannelScopes.FirstOrDefault();

        OnPropertyChanged(nameof(SelectedScope));
        OnPropertyChanged(nameof(HasScopeSelection));
        OnPropertyChanged(nameof(ScopeOwnerText));
        OnPropertyChanged(nameof(CanAddTaskToScope));
        RefreshScopeTasks();
    }

    /// <summary>防止「改 <c>scope.Enabled</c> → 触发 Toggled → 又回到这里」的自激。</summary>
    private bool _syncingScopeToggle;

    /// <summary>
    /// 任务执行页左侧每条通道行上的开关：确认这一条通道本轮要不要执行。
    ///
    /// 远程通道：写的是通道自己的 <c>enabled</c>（和「通道管理」页里那个「启用该通道」是**同一份配置**，
    /// 所以两处开关永远同步）。执行规划 <see cref="RdpChannelPlanner.Plan"/> 本来就会跳过
    /// 停用通道，因此执行链路一行都不用改。
    ///
    /// 本地执行：写 <see cref="AppConfig.LocalExecutionEnabled"/>（2026-11-03 起本地也能关）。
    /// 关掉只是本轮不下发本机那批任务，任务本身不删不移动。
    ///
    /// ⚠️ 刻意**不调** <see cref="RefreshChannelScopes"/>：那会整体重建 <c>ChannelScopes</c>，
    /// 而这里正处在 ToggleSwitch 的 <c>Toggled</c> 里 —— 控件还绑着刚被换掉的旧对象，
    /// 正是本项目反复出现的「集合整体替换 × 绑定源失效」崩法。改成就地刷这一行。
    /// </summary>
    internal bool SetScopeEnabled(ChannelScope scope, bool enabled, string correlation)
    {
        var rejected = _syncingScopeToggle || _applyingConfig ? "config-in-progress" :
            !scope.CanToggle || !ChannelScopes.Contains(scope) ? "invalid-scope" : null;
        if (rejected is not null)
        {
            FailureLog.Write("task-edit.scope-toggle-" + rejected, correlation: correlation, level: FailureLog.Level.Warning);
            return false;
        }

        _syncingScopeToggle = true;
        try
        {
            if (scope.IsLocal)
            {
                return SetLocalScopeEnabled(scope, enabled, correlation);
            }

            var channel = Config.Rdp.Channels.FirstOrDefault(
                c => string.Equals(c.Id, scope.Id, StringComparison.OrdinalIgnoreCase));

            if (channel is null)
            {
                FailureLog.Write("task-edit.scope-toggle-missing-channel", correlation: correlation, level: FailureLog.Level.Warning);
                return false;
            }

            // 列表项实体化时 x:Bind 会先填一次 IsOn，也会走到这里；值没变就空转，别落盘
            if (channel.Enabled == enabled)
            {
                scope.Enabled = enabled;
                return true;
            }

            var previous = channel.Enabled;
            if (!TrySaveEdit("task-edit.scope-toggle", correlation, () => channel.Enabled = enabled, () => channel.Enabled = previous))
                return false;

            // 就地刷新（顺序无妨，都是各自通知各自的绑定）
            scope.Enabled = channel.Enabled;
            scope.Subtitle = channel.ListSubtitle;
            scope.IsUsable = TaskScopePlanner.IsScopeUsable(channel, RdpSettings.Enabled);
            scope.HintText = TaskScopePlanner.HintFor(channel, RdpSettings.Enabled);

            AppendLog($"[会话通道] 通道「{channel.DisplayName}」已{(enabled ? "启用" : "停用")}"
                      + "，改动在下一次「开始执行」生效。");
            return true;
        }
        finally
        {
            _syncingScopeToggle = false;

            // 「用户拨了开关」就必须重算一次左侧「会话通道」子菜单，**不管这次有没有真的写进配置**。
            // 以前只在值真的变了（写盘之后）才发信号：一旦界面开关与配置因 ChannelScopes
            // 重建 / ListView 容器复用而不同步，就会走进「值没变」的空转分支，菜单永远不刷新。
            // 窗口那边自己延后一拍并合并重复触发；本地执行 / 空转这类无内容变化的情况
            // 会被签名短路消化掉，不会落在 Toggled 栈里，也没有额外副作用。
            try { RaiseChannelMenuChanged(); }
            catch (Exception error) { FailureLog.Write("task-edit.scope-toggle-refresh-menu", error, correlation); }
        }
    }

    /// <summary>
    /// 「本地执行」那一行的开关（2026-11-03 新增）：本轮要不要跑本机那批任务。
    ///
    /// <para>只落一个布尔，任务、顺序、归属一概不动 —— 关掉再打开，原样回来。
    /// 与远程通道开关的区别：远程关的是"这条通道"，本地关的是"主控端当前会话那一组"。</para>
    /// </summary>
    private bool SetLocalScopeEnabled(ChannelScope scope, bool enabled, string correlation)
    {
        // 列表项实体化时 x:Bind 会先填一次 IsOn，也会走到这里；值没变就空转，别落盘
        if (Config.LocalExecutionEnabled == enabled)
        {
            scope.Enabled = enabled;
            return true;
        }

        var previous = Config.LocalExecutionEnabled;
        if (!TrySaveEdit("task-edit.local-scope-toggle", correlation, () => Config.LocalExecutionEnabled = enabled,
            () => Config.LocalExecutionEnabled = previous))
            return false;

        // 就地刷新这一行（同远程通道：不重建集合）
        scope.Enabled = enabled;
        scope.IsUsable = enabled;
        scope.Subtitle = enabled ? "主控端当前账户" : "主控端当前账户 · 已停用";
        scope.HintText = enabled ? string.Empty : "本地执行已停用 —— 本轮不会执行";

        AppendLog(enabled
            ? "[本地执行] 已启用：本机任务会在下一次「开始执行」时一起跑。"
            : "[本地执行] 已停用：本机任务下一次「开始执行」时不会下发；任务本身保留，随时可以再打开。");
        return true;
    }

    /// <summary>按当前通道重算任务视图 + 通道内序号，并刷新各通道的任务数。</summary>
    public void RefreshScopeTasks()
    {
        ScopeTasks.Clear();

        var scope = _selectedScope;
        if (scope is not null)
        {
            var list = TaskScopePlanner.TasksForScope(Tasks, scope.Id);
            TaskScopePlanner.RenumberScope(list);
            foreach (var task in list)
            {
                ScopeTasks.Add(task);
            }
        }

        foreach (var item in ChannelScopes)
        {
            item.TaskCount = TaskScopePlanner.CountForScope(Tasks, item.Id);
        }

        OnPropertyChanged(nameof(ScopeTasks));
    }

    /// <summary>
    /// 反查 <see cref="TaskConfig.ChannelDisplay"/>：任务只存 channel_id，
    /// 给人看的名字得从通道配置里查（含"指向已删除通道"的情形）。
    /// </summary>
    private void RefreshTaskChannelDisplay()
    {
        var byId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var channel in Config.Rdp.Channels)
        {
            byId[channel.Id] = channel.DisplayName;
        }

        foreach (var task in Tasks)
        {
            var id = TaskScopePlanner.NormalizeId(task.ChannelId);
            task.ChannelDisplay = id.Length == 0
                ? "本地执行"
                : byId.TryGetValue(id, out var name) ? name : $"未知通道（{id}）";
        }
    }

    private void RaiseSessionsChanged()
    {
        OnPropertyChanged(nameof(Sessions));
        OnPropertyChanged(nameof(HasRemoteSession));
        SessionsChanged?.Invoke(this, EventArgs.Empty);
    }

    // ---------------- 通道管理（ChannelsPage，M4 / 计划书 §8.3） ----------------

    /// <summary>
    /// 通道列表的界面镜像。
    ///
    /// 为什么不让界面直接绑 <c>Config.Rdp.Channels</c>：那边是 <see cref="List{T}"/>，
    /// 增删不会通知界面；这里包一层 <see cref="ObservableCollection{T}"/>，
    /// 由 <see cref="ReloadChannels"/> 单向同步 —— **配置始终是唯一事实来源**，镜像只读不反写。
    /// </summary>
    public ObservableCollection<RdpChannel> Channels { get; } = new();

    private RdpChannel? _selectedChannel;
    private string _channelReadinessText = string.Empty;
    private string _channelSessionSummary = string.Empty;
    private string _channelAgentStatusText = string.Empty;
    private string _channelAgentActionText = string.Empty;
    private string _channelCredentialText = string.Empty;
    private string _channelGrantText = string.Empty;

    /// <summary>
    /// 通道预检的请求序号。快速切通道时只有最后一次探测能落地，
    /// 避免先发后至的旧结论盖掉新通道的显示。
    /// </summary>
    private int _readinessRequestSeq;

    /// <summary>
    /// 本机账户授权按「机器 + 账户」串行（计划书 §6）：同一账户被多条通道复用时，
    /// 后到的那次等前一次做完，然后查到"已是管理员"就不再重复弹框/记账。
    /// 单机单用户场景，一把信号量足够，不必按账户分桶。
    /// </summary>
    private readonly SemaphoreSlim _grantGate = new(1, 1);

    /// <summary>正在授权的通道 id。连点两次「保存凭据」时不重复弹框、不重复记账。</summary>
    private readonly HashSet<string> _grantInFlight = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>各通道最近一次的管理员授权结果（按通道 id 存，切通道不互相覆盖）。</summary>
    private readonly Dictionary<string, string> _channelGrantTexts = new(StringComparer.OrdinalIgnoreCase);

    private RelayCommand? _addChannelCommand;
    private AsyncRelayCommand? _removeChannelCommand;
    private RelayCommand? _refreshChannelCommand;
    private RelayCommand? _clearChannelCredentialCommand;
    private RelayCommand? _deployChannelAgentCommand;
    private RelayCommand? _openChannelBridgeFolderCommand;

    /// <summary>当前正在编辑的通道（通道编辑卡的绑定源）。为 null 时卡片整体不可用。</summary>
    public RdpChannel? SelectedChannel
    {
        get => _selectedChannel;
        set
        {
            if (!SetProperty(ref _selectedChannel, value))
            {
                return;
            }

            OnPropertyChanged(nameof(HasSelectedChannel));
            OnPropertyChanged(nameof(ChannelResolutionKey));
            OnPropertyChanged(nameof(ChannelBridgeDir));
            RefreshChannelReadiness();
        }
    }

    public bool HasSelectedChannel => _selectedChannel is not null;

    /// <summary>该通道的预检结论（环境层面能不能连）。</summary>
    public string ChannelReadinessText
    {
        get => _channelReadinessText;
        private set => SetProperty(ref _channelReadinessText, value);
    }

    public string ChannelSessionSummary
    {
        get => _channelSessionSummary;
        private set => SetProperty(ref _channelSessionSummary, value);
    }


    /// <summary>该通道的代理状态（「已部署/在线」两件事分开说，与全局页口径一致）。</summary>
    public string ChannelAgentStatusText
    {
        get => _channelAgentStatusText;
        private set => SetProperty(ref _channelAgentStatusText, value);
    }

    /// <summary>
    /// 上一次「部署会话代理 / 开启登录自启」的回执。
    ///
    /// <para>为什么要单开一个属性，而不是继续用 <c>RdpStatusText</c>：那是"动作发生时"的
    /// 瞬时反馈，刷新预检时不会清。2026-12-01 现场就出现了这种自相矛盾的卡片 ——
    /// 上面一行是实时判据「尚未部署会话代理」，下面一行还挂着半小时前的
    /// 「会话代理已部署（目标账户需注销重连才生效）」。这里分成两条通道：
    /// 实时判据归 <see cref="ChannelAgentStatusText"/>，动作回执归本属性，
    /// 并由 <see cref="RefreshChannelReadiness"/> 在每次重新检查时清空。</para>
    /// </summary>
    public string ChannelAgentActionText
    {
        get => _channelAgentActionText;
        private set => SetProperty(ref _channelAgentActionText, value);
    }

    /// <summary>该通道的凭据是否已存（文案版，供列表与编辑卡显示）。</summary>
    public string ChannelCredentialText
    {
        get => _channelCredentialText;
        private set => SetProperty(ref _channelCredentialText, value);
    }

    /// <summary>
    /// 该通道最近一次的本机管理员授权结果。与「凭据」是两件事：
    /// 凭据保存成功不代表授权成功，反之亦然（计划书 §4.1 第 7 条）。
    /// </summary>
    public string ChannelGrantText
    {
        get => _channelGrantText;
        private set => SetProperty(ref _channelGrantText, value);
    }

    /// <summary>该通道的分辨率档位（按通道存，不再共用一个全局档位）。</summary>
    public string ChannelResolutionKey => RdpResolutions.ToValue(
        _selectedChannel?.DesktopWidth ?? 0, _selectedChannel?.DesktopHeight ?? 0, allowCustom: true);

    internal void SaveChannelResolutionPreset(RdpChannel channel, string key)
    {
        if (!ReferenceEquals(channel, _selectedChannel) || !Config.Rdp.Channels.Contains(channel)
            || key == ChannelResolutionKey || !RdpResolutions.Items.Any(item => item.Key == key))
        {
            return;
        }

        TrySaveChannelResolution(channel, RdpResolutions.Parse(key));
    }

    private bool TrySaveChannelResolution(RdpChannel channel, (int Width, int Height) resolution)
    {
        var previousWidth = channel.DesktopWidth;
        var previousHeight = channel.DesktopHeight;
        channel.DesktopWidth = resolution.Width;
        channel.DesktopHeight = resolution.Height;

        if (!SaveConfig())
        {
            channel.DesktopWidth = previousWidth;
            channel.DesktopHeight = previousHeight;
            return false;
        }

        OnPropertyChanged(nameof(ChannelResolutionKey));
        OnPropertyChanged(nameof(ChannelResolutionLabel));
        return true;
    }

    public string ChannelResolutionLabel => _selectedChannel is null
        ? "（未选择通道）"
        : RdpResolutions.Label(_selectedChannel.DesktopWidth, _selectedChannel.DesktopHeight);

    /// <summary>该通道的指令桥目录（留空 bridge_path 时按账户名派生，与目标会话里的代理算出来的一致）。</summary>
    public string ChannelBridgeDir => _selectedChannel is null
        ? string.Empty
        : RdpChannelPaths.Resolve(_selectedChannel.BridgePath, _selectedChannel.User);

    /// <summary>
    /// 把配置里的通道同步进界面镜像，并尽量保住当前选中的那条。
    ///
    /// <paramref name="refreshReadiness"/> 默认 true；<c>Initialize()</c> 里传 false ——
    /// 预检要跑 tasklist / powershell / reg，启动路径上没必要为"用户还没打开的页面"付这笔钱，
    /// 页面 <c>OnLoaded</c> 会自己刷新一次。
    /// </summary>
    public void ReloadChannels(bool refreshReadiness = true)
    {
        var keepId = _selectedChannel?.Id;
        // UI mirrors may refresh before a draft/import is durable. Only SaveConfigNow reconciles endpoints.

        Channels.Clear();
        foreach (var channel in Config.Rdp.Channels)
        {
            Channels.Add(channel);
        }

        // 选中项按 id 复原：集合被清空重建后原引用已失效，直接用旧引用会让编辑卡显示空白
        _selectedChannel = Channels.FirstOrDefault(c => c.Id == keepId) ?? Channels.FirstOrDefault();

        OnPropertyChanged(nameof(SelectedChannel));
        OnPropertyChanged(nameof(HasSelectedChannel));
        OnPropertyChanged(nameof(ChannelResolutionKey));
        OnPropertyChanged(nameof(ChannelResolutionLabel));
        OnPropertyChanged(nameof(ChannelBridgeDir));
        OnPropertyChanged(nameof(Channels));

        // 通道列表是 List，增删不产生集合通知 —— 重挂一次订阅，让新通道的字段改动也能自动保存
        HookRdpForAutoSave();

        RefreshChannelScopes();

        if (refreshReadiness)
        {
            RefreshChannelReadiness();
        }
    }

    /// <summary>
    /// 选中通道的预检。与全局 <see cref="RefreshRdpReadiness"/> 的区别：参数全部来自该通道，
    /// 结果的文案分开存，避免两条通道互相覆盖。
    /// </summary>
    /// <remarks>
    /// 探测里有 <c>net user</c> / <c>schtasks /query</c> 这些外部进程，还有 WTS 会话枚举与
    /// 凭据管理器读取，同步跑在 UI 线程会把切页卡住约一秒（2026-12-03 实测）。
    /// 这里只做轻量的回执清空与参数快照，重活丢线程池，结果用 <see cref="_dispatcher"/> 搬回
    /// UI 线程再写属性 —— 与设置页的 RefreshRdpSectionAsync 同一条纪律。
    /// <para>并发保护：<see cref="_readinessRequestSeq"/> 让快速切通道时只有最后一次探测能落地。</para>
    /// </remarks>
    public void RefreshChannelReadiness()
    {
        // 实时判据要盖掉上一次的动作回执：不清的话卡片会同时出现
        // 「尚未部署会话代理」和「会话代理已部署（需注销重连）」两句互相打架的话。
        // 这段留在调用线程同步执行 —— 部署代理那类调用点紧接着写回执（见 DeployChannelAgent）
        // 才不会被异步探测的结果盖掉。
        ChannelAgentActionText = string.Empty;

        var channel = _selectedChannel;
        if (channel is null)
        {
            ChannelReadinessText = "还没有通道 —— 点「新建」加一条。";
            ChannelSessionSummary = "－";
            ChannelAgentStatusText = "－";
            ChannelCredentialText = "－";
            ChannelGrantText = "－";
            OnPropertyChanged(nameof(ChannelBridgeDir));
            return;
        }

        // 参数在 UI 线程取快照：后台不能读用户正在编辑的通道字段。
        var seq = ++_readinessRequestSeq;
        var channelId = channel.Id;
        var host = channel.Host;
        var user = channel.User;
        var credentialSaved = channel.CredentialSaved;
        var bridgePath = channel.BridgePath;

        _ = ProbeAndApplyChannelReadinessAsync(
            seq, channelId, channel, host, user, credentialSaved, bridgePath);
    }

    private async Task ProbeAndApplyChannelReadinessAsync(
        int seq, string channelId, RdpChannel channel,
        string host, string user, bool credentialSaved, string? bridgePath)
    {
        try
        {
            var (readiness, session) = await Task.Run(() =>
            {
                // Readiness only reads facts, including the absence of a bridge directory.
                var result = ChannelReadinessProbe.CheckReadiness(host, user, credentialSaved, bridgePath);
                var found = result.IsLocal ? RdpSessionService.FindSession(user) : null;
                return (result, found);
            });

            // ⚠️ await 之后不保证回到 UI 线程（工程铁律），必须显式投递。
            EnqueueUi(() =>
            {
                if (!IsCurrentReadinessRequest(seq, channelId)) return;
                ApplyChannelReadiness(channel, readiness, session);
            }, channelId, "publish-channel-readiness");
        }
        catch (Exception ex)
        {
            FailureLog.Write("channel.readiness", ex, channelId, seq);
            AppendLog($"[通道预检] 探测失败（{channelId}）：{ex.GetType().Name}: {ex.Message}");
            EnqueueUi(() =>
            {
                if (!IsCurrentReadinessRequest(seq, channelId)) return;
                ChannelReadinessText = "预检失败，请点「重新检查」重试。";
                ChannelSessionSummary = "－";
                ChannelAgentStatusText = "－";
                ChannelCredentialText = "－";
                ChannelGrantText = CurrentChannelGrantText(channelId);
            }, channelId, "publish-channel-readiness-failure");
        }
    }

    private bool IsCurrentReadinessRequest(int seq, string channelId) =>
        seq == _readinessRequestSeq
        && string.Equals(_selectedChannel?.Id, channelId, StringComparison.Ordinal);

    private string CurrentChannelGrantText(string channelId) =>
        _channelGrantTexts.TryGetValue(channelId, out var text) ? text : "－";

    private void ApplyChannelReadiness(
        RdpChannel channel, RdpReadiness readiness, RdpSessionInfo? session)
    {
        var notes = new List<string>();
        if (readiness.EditionNote.Length > 0)
        {
            notes.Add(readiness.EditionNote);
        }

        notes.AddRange(readiness.Notes);

        if (readiness.IsLocal)
        {
            ChannelSessionSummary = session is null
                ? "目标账户当前没有会话"
                : $"会话 {session.Id} · {session.UserName} · {session.StateText}";
        }
        else
        {
            ChannelSessionSummary = $"远程主机 {RdpTargets.Normalize(channel.Host)}：会话状态无法在本机枚举";
        }

        ChannelReadinessText = readiness.Problems.Count == 0
            ? (notes.Count == 0 ? "环境就绪，可以连接。" : $"环境就绪，可以连接。（{string.Join("；", notes)}）")
            : string.Join("；", readiness.Problems);

        ChannelAgentStatusText = DescribeAgentStatus(readiness);
        ChannelCredentialText = readiness.CredentialSaved ? "已保存" : "未保存";
        ChannelGrantText = CurrentChannelGrantText(channel.Id);

        channel.CredentialSaved = readiness.CredentialSaved;
        OnPropertyChanged(nameof(ChannelResolutionKey));
        OnPropertyChanged(nameof(ChannelResolutionLabel));
        OnPropertyChanged(nameof(ChannelBridgeDir));
    }

    public ICommand AddChannelCommand => _addChannelCommand ??= new RelayCommand(AddChannel);

    /// <summary>
    /// 删除通道。<c>CommandParameter</c> 是 <see cref="RdpChannel"/>，不传则删选中的那条。
    /// 里面有任务时会先弹框问归属（计划书 D5），所以是异步命令。
    /// </summary>
    public ICommand RemoveChannelCommand => _removeChannelCommand ??= new AsyncRelayCommand(RemoveChannelAsync);

    public ICommand RefreshChannelCommand => _refreshChannelCommand ??= new RelayCommand(RefreshChannelReadiness);

    public ICommand ClearChannelCredentialCommand =>
        _clearChannelCredentialCommand ??= new RelayCommand(ClearChannelCredential);

    public ICommand DeployChannelAgentCommand =>
        _deployChannelAgentCommand ??= new RelayCommand(DeployChannelAgent);

    public ICommand OpenChannelBridgeFolderCommand =>
        _openChannelBridgeFolderCommand ??= new RelayCommand(OpenChannelBridgeFolder);

    private void AddChannel()
    {
        var channel = new RdpChannel
        {
            Id = RdpChannel.NewId(),
            Name = $"通道 {Config.Rdp.Channels.Count + 1}",
            // 新通道继承全局的默认值（约定见计划书 §4.1：旧字段是"新建通道时的默认值"）。
            // 分辨率例外：全局字段还是「自适应」(0) 时不要继承 —— 那会让新通道的桌面尺寸
            // 跟着画面区域变，同一套任务换台显示器就全错位，所以回落到固定的 1920 × 1080。
            Host = RdpSettings.TargetHost,
            BridgePath = RdpSettings.BridgePath,
            // 收尾不再继承全局值：它已经归任务的收尾行所有（见《任务类型与收尾计划书》§3）
            DesktopWidth = RdpSettings.DesktopWidth > 0
                ? RdpSettings.DesktopWidth
                : RdpResolutions.DefaultWidth,
            DesktopHeight = RdpSettings.DesktopHeight > 0
                ? RdpSettings.DesktopHeight
                : RdpResolutions.DefaultHeight,
        };
        channel.Sanitize(Config.Rdp.Channels.Count + 1);

        Config.Rdp.Channels.Add(channel);
        SaveConfig();
        ReloadChannels();
        SelectedChannel = Channels.FirstOrDefault(c => c.Id == channel.Id);
        AppendLog($"[会话通道] 新建通道「{channel.DisplayName}」（{channel.Host} / 待填账户）");
    }

    private async Task RemoveChannelAsync(object? parameter)
    {
        var channel = parameter as RdpChannel ?? _selectedChannel;
        if (channel is null)
        {
            return;
        }

        if (IsRunning || IsRdpBusy)
        {
            await DialogHelper.ShowMessageAsync("提示", "正在执行任务，先停止执行再改通道。");
            return;
        }

        var affected = TaskScopePlanner.TasksForScope(Tasks, channel.Id);

        // 收尾任务随通道一起消失：它表达的是"这条通道跑完做什么"，改派到别的通道会让目标
        // 通道多出第二条收尾（破坏"每通道恰好一条"）。先摘掉，再问其余任务的归属。
        var removedFinish = affected.Where(t => t is not null && TaskTypeResolver.IsFinish(t)).ToList();
        foreach (var finish in removedFinish)
        {
            Tasks.Remove(finish);
        }

        if (removedFinish.Count > 0)
        {
            affected = affected.Where(t => t is not null && !TaskTypeResolver.IsFinish(t)).ToList();
        }

        // 有任务指向它就先问清归属 —— 删完不管，那些任务会变成"未知通道"被静默跳过，
        // 而且在任务页里还找不到它们（计划书 D5/D6）。
        var reassignTo = TaskScopePlanner.LocalScopeId;
        if (affected.Count > 0)
        {
            var picked = await PromptReassignAsync(channel, affected);
            if (picked is null)
            {
                return;   // 取消删除
            }

            reassignTo = picked;

            if (!string.Equals(picked, TaskScopePlanner.KeepOrphan, StringComparison.Ordinal))
            {
                foreach (var task in affected)
                {
                    task.ChannelId = TaskScopePlanner.NormalizeId(picked);
                }

                // 目标 scope 原本可能是空的（没有收尾行）—— 现在它有任务了，补上那条
                TaskScopePlanner.EnsureFinishTask(Tasks, reassignTo, Config.Rdp.Channels);
                TaskScopePlanner.NormalizeOrdersByChannel(Tasks, Config.Rdp.Channels);
            }
        }

        Config.Rdp.Channels.Remove(channel);
        _channelMstsc.Remove(channel.Id);
        DisposeMstscaxSurface(channel.Id);
        SaveConfig();
        ReloadChannels();

        var tail = affected.Count == 0
            ? string.Empty
            : string.Equals(reassignTo, TaskScopePlanner.KeepOrphan, StringComparison.Ordinal)
                ? $"，{affected.Count} 个任务仍指向它（会显示为「未知通道」，本轮不执行）"
                : $"，{affected.Count} 个任务已改派到「{DescribeScope(reassignTo)}」";
        AppendLog($"[会话通道] 已删除通道「{channel.DisplayName}」{tail}。");
    }

    /// <summary>把 scope id 说成人话（日志用）。</summary>
    private string DescribeScope(string scopeId)
    {
        if (TaskScopePlanner.NormalizeId(scopeId).Length == 0)
        {
            return "本地执行";
        }

        var scope = ChannelScopes.FirstOrDefault(s => string.Equals(s.Id, scopeId, StringComparison.OrdinalIgnoreCase));
        return scope?.Name ?? scopeId;
    }

    /// <summary>
    /// 删除通道时问"里面的任务交给谁"。
    /// 返回目标 scope id（空串 = 本地执行）或 <see cref="TaskScopePlanner.KeepOrphan"/>；**null = 取消删除**。
    /// </summary>
    private async Task<string?> PromptReassignAsync(RdpChannel channel, IReadOnlyList<TaskConfig> affected)
    {
        if (App.MainWindow?.Content.XamlRoot is null)
        {
            // 没有窗口（例如冒烟/无人值守）时按推荐默认值走：移回本地执行
            return TaskScopePlanner.LocalScopeId;
        }

        var names = string.Join("、", affected.Take(5).Select(t => t.DisplayName));
        if (affected.Count > 5)
        {
            names += $" 等 {affected.Count} 个";
        }

        var box = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinWidth = 280,
            DisplayMemberPath = "Value",
            SelectedValuePath = "Key",
        };

        box.Items.Add(new KeyValuePair<string, string>(TaskScopePlanner.LocalScopeId, "本地执行（当前会话）"));

        foreach (var scope in ChannelScopes)
        {
            // 排除正要删的那条，以及"未知通道"组（改派过去等于没解决）
            if (scope.IsMissing || string.Equals(scope.Id, channel.Id, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            box.Items.Add(new KeyValuePair<string, string>(scope.Id, scope.Name));
        }

        box.Items.Add(new KeyValuePair<string, string>(TaskScopePlanner.KeepOrphan, "保持未知（这些任务本轮不执行）"));
        box.SelectedIndex = 0;

        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = $"通道「{channel.DisplayName}」下有 {affected.Count} 个任务：{names}",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(new TextBlock
        {
            Text = "删掉通道后，这些任务交给谁？",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.7,
        });
        panel.Children.Add(box);

        var dialog = new ContentDialog
        {
            Title = "删除通道",
            Content = panel,
            PrimaryButtonText = "确定",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = App.MainWindow.Content.XamlRoot,
        };

        var result = await DialogHelper.ShowAsync(dialog);
        return result == ContentDialogResult.Primary
            ? box.SelectedValue as string ?? TaskScopePlanner.LocalScopeId
            : null;
    }

    /// <summary>保存选中通道的凭据到 Windows 凭据管理器（按 host|user 一条，通道之间互不覆盖）。</summary>
    public void SaveChannelCredential(string password)
    {
        var channel = _selectedChannel;
        if (channel is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(channel.User))
        {
            _ = DialogHelper.ShowMessageAsync("提示", "请先填写该通道的目标账户名。");
            return;
        }

        if (password.Length == 0)
        {
            _ = DialogHelper.ShowMessageAsync("提示", "请填写该账户的登录密码。");
            return;
        }

        if (!RdpSessionService.SaveCredential(channel.Host, channel.User, password, out var message, channel.Id))
        {
            _ = DialogHelper.ShowMessageAsync("保存失败", message);
            return;
        }

        if (RdpSessionService.TryLoadPassword(channel.Host, channel.User) is null)
        {
            AppendLog($"[会话通道] 警告：「{channel.DisplayName}」的凭据写入后无法读回，远程桌面可能无法自动登录。");
        }

        channel.CredentialSaved = true;
        if (!_agentSessions.RefreshKey(channel, password))
        {
            // 密钥没写进去，代理下次重连仍拿旧 key 认证 —— 现场表现是"代理明明起来了却连不上"。
            // 只写一行日志等于把这条线索埋起来，所以必须弹窗明说。
            AppendLog($"[会话通道] 警告：「{channel.DisplayName}」的代理密钥更新失败，需要重新部署会话代理。");
            _ = DialogHelper.ShowMessageAsync(
                "代理密钥未更新",
                $"「{channel.DisplayName}」的登录密码已保存，但会话代理的连接密钥没能更新"
                + "（多半是 ProgramData 下的目录权限被改过）。\n\n"
                + "在这个问题解决之前，目标账户登录后代理会因认证失败而连不上主控，"
                + "界面看起来就像「代理没启动」。\n\n"
                + "处理办法：检查 %ProgramData%\\Yomori\\rdp 的权限后，重新部署会话代理。");
        }

        // 正在编辑的就是"当前设置"那条时，同步回全局字段：单通道快入口仍然读 RdpSettings
        if (string.Equals(channel.Id, SettingsChannelId, StringComparison.Ordinal))
        {
            RdpSessionService.PendingPassword = password;
        }

        SaveConfig();
        AppendLog($"[会话通道] 已保存「{channel.DisplayName}」的凭据（{RdpTargets.Normalize(channel.Host)}|{channel.User}，配置文件不保存密码）。");
        RefreshChannelReadiness();

        // 保存账户 = 明确提交动作：本机通道顺手完成组授权（计划书 §8）。
        // 字段失焦 / 导入配置都走不到这里，那些路径不修改系统权限。
        StartAccountAuthorization(channel);

        // 同上：保存凭据意味着这个账户正式添加进 Yomori，顺手补一次密码永不过期标志位。
        MaintainChannelPasswordPolicyQuietly("保存凭据");
    }

    /// <summary>
    /// 保存凭据之后的本机账户授权。fire-and-forget：失败只记日志/状态，不打断保存流程。
    /// </summary>
    /// <remarks>
    /// <para>统一管理员策略（2026-10-26 增量计划书 §4、§5.3）：不再读系统版本、不再看
    /// Remote Desktop Users 组，先查「是不是已经管理员」，是就什么都不做，
    /// 不是才弹一次统一确认。</para>
    /// <para>计划书 §6：同一账户被多条通道复用时按「机器 + 账户」串行 —— 用一把信号量排队，
    /// 后到的那次会在前一次完成后查到"已是管理员"，于是不再重复弹框、也不重复记账。</para>
    /// </remarks>
    private void StartAccountAuthorization(RdpChannel channel)
    {
        // 账户名必须在**此刻**取快照：用户可能在授权对话框弹着的时候又去改了通道
        var channelId = channel.Id;
        var account = channel.User;
        var displayName = channel.DisplayName;
        var host = channel.Host;

        _ = AuthorizeLocalAccountAsync(channelId, host, account, displayName);
    }

    private async Task AuthorizeLocalAccountAsync(string channelId, string host, string account, string displayName)
    {
        try
        {
            if (!Config.Rdp.Enabled)
            {
                AppendLog("[账户授权] 未开启「在远程桌面会话中执行」，跳过本机账户授权。");
                return;
            }

            if (!RdpTargets.IsLocal(host))
            {
                // 远端机器上的同名账户与本机无关：不碰本机账户，也不把它算成"已授权"
                var remoteNote = "已保存远程通道；请在目标计算机设置管理员账户，未修改主控机账户。";
                SetChannelGrantText(channelId, remoteNote);
                AppendLog($"[账户授权] 「{displayName}」是远程通道（{RdpTargets.Normalize(host)}），{remoteNote}");
                return;
            }

            // 串行化：同一账户的多条通道、以及连点两次保存，都排队过这一处
            await _grantGate.WaitAsync();

            try
            {
                if (!_grantInFlight.Add(channelId))
                {
                    // 同一通道已有一轮在跑（多半正停在确认框上）：不重复弹框
                    AppendLog($"[账户授权] 「{displayName}」已有一轮授权在进行，本次跳过。");
                    return;
                }

                try
                {
                    SetChannelGrantText(channelId, "正在检查该账户是否已是本机管理员…");

                    var precheck = await Task.Run(() => LocalGroupMembershipService.Inspect(account));

                    if (precheck.Failure.Length > 0)
                    {
                        SetChannelGrantText(channelId, precheck.Failure);
                        AppendLog($"[账户授权] 「{displayName}」未授权：{precheck.Failure}{DescribeEditionSuffix()}");
                        return;
                    }

                    if (precheck.AlreadyAdministrator)
                    {
                        const string text = "账户已是本机管理员，无需修改。";
                        SetChannelGrantText(channelId, text);
                        AppendLog($"[账户授权] 「{displayName}」{text}（{precheck.AccountSid}）");
                        return;
                    }

                    // 到这里一定是「账户存在 + 确认不是管理员」：统一弹一次确认
                    var confirmed = await ShowGrantDialogOnUiThreadAsync(account, channelId);

                    if (confirmed != ContentDialogResult.Primary)
                    {
                        SetChannelGrantText(channelId, "凭据已保存；管理员授权已取消。");
                        AppendLog("[账户授权] 用户取消，未改动任何组成员；凭据仍然保留。");
                        return;
                    }

                    // 确认期间用户可能又改了通道：目标已经不是刚才确认的那个账户/机器，就别授了
                    if (!IsStillConfirmedTarget(channelId, account))
                    {
                        const string changed = "通道账户在确认期间被修改，本次未做任何授权。";
                        SetChannelGrantText(channelId, changed);
                        AppendLog($"[账户授权] 「{displayName}」{changed}（确认对象：{account}）");
                        return;
                    }

                    SetChannelGrantText(channelId, "正在授予管理员权限…");

                    var result = await Task.Run(() =>
                        LocalGroupMembershipService.AuthorizeAsAdministrator(account, precheck.AccountSid));

                    // 结果文字是绑定属性：一律收口到 UI 线程（await Task.Run 的续体不保证回来）
                    SetChannelGrantText(channelId, DescribeGrantResult(result));
                    AppendLog($"[账户授权] 「{displayName}」{result.Message}"
                              + (result.Detail.Length > 0 ? $"　{result.Detail}" : "")
                              + (result.RecordSaved ? "（已记入 grants.jsonl）" : "（授权记录写入失败）"));
                }
                finally
                {
                    _grantInFlight.Remove(channelId);
                }
            }
            finally
            {
                _grantGate.Release();
            }
        }
        catch (Exception ex)
        {
            FailureLog.Write("local-account.authorize-flow", ex, level: FailureLog.Level.Warning, localOnly: true);
            // fire-and-forget：异常绝不能放出去，否则就是未观察异常
            SetChannelGrantText(channelId, "管理员授权过程出错，详见运行日志。");
            AppendLog($"[账户授权] 异常：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>统一的管理员授权确认框。家庭版与非家庭版使用同一份内容，不再解释 SKU。</summary>
    private Task<ContentDialogResult> ShowAdministratorGrantDialog(string account)
    {
        var qualified = RdpGrantPlanner.QualifiedName(Environment.MachineName, account);

        return DialogHelper.ShowMessageAsync(
            "设为本机管理员",
            $"将把此计算机上的账户「{qualified}」设为管理员。该账户将获得本机管理员权限，"
            + "可管理系统设置和其他用户。原有组成员关系保持不变。是否继续？"
            + Environment.NewLine + Environment.NewLine
            + "取消仅取消管理员授权；已经成功保存的凭据会保留。",
            closeText: "取消",
            primaryText: "确认设为管理员");
    }

    /// <summary>
    /// 确认框关掉之后复核一次「要授权的对象还是刚才那个」。
    /// </summary>
    /// <remarks>
    /// 用户在确认框弹着的这段时间里完全可能切到别的通道、改掉账户名或把主机改成远程地址。
    /// 那时按旧快照继续授权，就是把管理员身份授给了"用户没确认过"的对象 ——
    /// 计划书 §4.1 第 6 条要求重新核对 SID 与通道目标，这就是那一步。
    /// </remarks>
    private bool IsStillConfirmedTarget(string channelId, string account)
    {
        var channel = Config.Rdp.Channels.FirstOrDefault(
            c => string.Equals(c.Id, channelId, StringComparison.Ordinal));

        if (channel is null)
        {
            return false;   // 通道在确认期间被删掉了
        }

        if (!RdpTargets.IsLocal(channel.Host))
        {
            return false;
        }

        return string.Equals(
            RdpGrantPlanner.BareAccountName(channel.User),
            RdpGrantPlanner.BareAccountName(account),
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 在 UI 线程上开确认框并等结果。
    /// </summary>
    /// <remarks>
    /// 为什么要多这一层：<c>ContentDialog</c> 必须在 UI 线程上创建与显示，
    /// 而本方法的上游是 <c>await Task.Run(...)</c>，其续体<b>不保证</b>回到 UI 线程。
    /// 在别的线程上 new ContentDialog 会拿到 <c>0x8001010E</c>，而 <see cref="DialogHelper"/>
    /// 会把它吞成「取消」—— 表现就是"点了保存、什么都没发生、也没授权"，查起来极费劲。
    /// </remarks>
    private async Task<ContentDialogResult> ShowGrantDialogOnUiThreadAsync(string account, string correlation)
    {
        if (_dispatcher.HasThreadAccess)
        {
            return await ShowAdministratorGrantDialog(account);
        }

        var tcs = new TaskCompletionSource<ContentDialogResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!EnqueueUi(() => _ = ShowOnUiThreadAsync(), correlation))
        {
            // 队列已关闭（窗口正在关）：按取消处理，别让调用方死等
            return ContentDialogResult.None;
        }

        return await tcs.Task;

        async Task ShowOnUiThreadAsync()
        {
            try
            {
                tcs.SetResult(await ShowAdministratorGrantDialog(account));
            }
            catch (Exception ex)
            {
                FailureLog.Write("channel.grant-dialog.execute", ex, correlation);
                tcs.SetException(ex);
            }
        }
    }

    /// <summary>把授权结果翻成一句用户能直接读的话（计划书 §4.2 的六种结果）。</summary>
    private static string DescribeGrantResult(RdpGrantResult result)
    {
        var text = result.Outcome switch
        {
            RdpGrantOutcome.AlreadyMember => "账户已是本机管理员，无需修改。",
            RdpGrantOutcome.AddedAdministrators =>
                "已将账户设为本机管理员。新权限需要该账户注销并重新登录后才生效（已有会话不会被自动断开）。",
            RdpGrantOutcome.Unconfirmed => "管理员授权结果未确认，请重新检查。",
            RdpGrantOutcome.Failed => $"凭据保存状态：已保存；管理员授权失败：{result.Message}",
            RdpGrantOutcome.Refused => $"凭据保存状态：已保存；管理员授权未执行：{result.Message}",
            RdpGrantOutcome.SkippedRemote =>
                "已保存远程通道；请在目标计算机设置管理员账户，未修改主控机账户。",
            _ => result.Message,
        };

        if (!result.RecordSaved && result.WasAddedThisRound)
        {
            text += "（管理员已授予，但授权记录保存失败）";
        }

        return text;
    }

    /// <summary>日志里附带的系统版本信息。**只作诊断**，不参与任何授权判断。</summary>
    private static string DescribeEditionSuffix()
    {
        try
        {
            var (edition, editionId, productName) = LocalGroupMembershipService.DetectEdition();
            return $"（诊断：{RdpEditions.Label(edition)}，EditionID={editionId}，ProductName={productName}）";
        }
        catch (Exception error)
        {
            FailureLog.Write("local-account.format-edition", error, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return "";
        }
    }

    /// <summary>
    /// 把授权结果写到该通道的状态里。绑定属性只能在 UI 线程上改，
    /// 而本方法会被后台续体调用（<c>await Task.Run</c> 之后不保证回到 UI 线程）。
    /// </summary>
    private void SetChannelGrantText(string channelId, string text)
    {
        RunOnUiThreadSync(() =>
        {
            _channelGrantTexts[channelId] = text;

            if (string.Equals(_selectedChannel?.Id, channelId, StringComparison.Ordinal))
            {
                ChannelGrantText = text;
            }
        }, channelId);
    }

    public void ClearChannelCredential()
    {
        var channel = _selectedChannel;
        if (channel is null)
        {
            return;
        }

        RdpSessionService.DeleteCredential(channel.Host, channel.User);
        channel.CredentialSaved = false;
        SaveConfig();
        AppendLog($"[会话通道] 已删除「{channel.DisplayName}」的凭据。");
        RefreshChannelReadiness();
    }

    /// <summary>
    /// 部署会话代理（公共启动目录快捷方式）。代理是**全机器共用一份**的，
    /// 所以部署动作本身与通道无关，但"目标账户"要取自当前通道 ——
    /// 部署前要读它那路桥判断代理是不是正在跑任务（跑着就不能动）。
    /// </summary>
    private void DeployChannelAgent()
    {
        var channel = _selectedChannel;

        IsRdpBusy = true;
        RdpStatusText = "正在部署会话代理（首次会复制程序文件，稍等）…";
        AppendLog("[会话通道] 正在部署会话代理：把程序复制到所有用户都能访问的公共目录，"
            + "并按配置里的每条通道注册登录自启任务…");

        var bridge = channel?.BridgePath ?? RdpSettings.BridgePath;
        var targetUser = channel?.User ?? RdpSettings.TargetUser;
        // 端口来自通道配置（agent_port）：写进计划任务的 --connect:，换端口等于重新注册任务
        var agentPort = channel?.AgentPort ?? RdpSettings.TargetAgentPort;
        var correlation = channel?.Id;
        if (string.IsNullOrWhiteSpace(correlation)) correlation = Guid.NewGuid().ToString("N")[..12];
        _ = DeployAsync();

        async Task DeployAsync()
        {
            bool ok;
            string message;
            try
            {
                (ok, message) = await Task.Run(() =>
                {
                    var result = RdpSessionService.DeployAgent(out var detail, bridge, targetUser, agentPort);
                    return (result, detail);
                }).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                FailureLog.Write("channel.deploy-agent", error, correlation, agentPort);
                ok = false;
                message = $"部署会话代理时发生异常。诊断编号 {correlation}。";
            }

            EnqueueUi(() =>
            {
                IsRdpBusy = false;
                if (ok)
                {
                    AppendLog($"[会话通道] 会话代理：{Flatten(message)}");
                    RdpStatusText = ReportAgentDeployed(message)
                        ? "会话代理已部署（目标账户需注销重连才生效）"
                        : "会话代理已部署";
                }
                else
                {
                    // 失败原因可能是文件被占用 / PowerShell 报错 / 真的缺管理员权限。
                    // 不替用户下"就是缺权限"的结论 —— message 里已经带了真实报错与判断依据。
                    AppendLog($"[会话通道] 会话代理部署失败：{Flatten(message)}");
                    RdpStatusText = "会话代理部署失败";
                    _ = DialogHelper.ShowMessageAsync("部署失败", message);
                }

                RefreshChannelReadiness();
                // 回执必须写在刷新之后：RefreshChannelReadiness 会把它清空（见那里的注释）
                ChannelAgentActionText = ok
                    ? (ReportAgentDeployed(message)
                        ? "上次操作：会话代理已部署（目标账户需注销重连才生效）"
                        : "上次操作：会话代理已部署")
                    : "上次操作：部署失败 —— " + Flatten(message);
                RefreshRdpReadiness();
            }, correlation, "publish-channel-agent-deployment");
        }
    }

    private void OpenChannelBridgeFolder()
    {
        var channel = _selectedChannel;
        var dir = channel is null
            ? RdpChannelPaths.Resolve(RdpSettings.BridgePath, RdpSettings.TargetUser)
            : RdpChannelPaths.Resolve(channel.BridgePath, channel.User);

        var bridge = RdpBridge.For(dir);
        bridge.EnsureDirectory();
        bridge.OpenBridgeFolder();
    }

    /// <summary>
    /// 轻量落盘：把编辑框里的改动写进 config.json 并刷新任务页下拉与列表副标题。
    ///
    /// 输入框失焦时会调它 —— 通道名/主机/账户这类文本没有"选中即保存"的时机，
    /// 只靠一个「保存」按钮的话，用户填完直接切页面就丢了。
    /// 刻意不刷新预检（那要跑 tasklist / powershell / reg，失焦太频繁了扛不住）。
    /// </summary>
    public void PersistChannelEdits() => PersistChannelEdits(_selectedChannel, null);

    private bool PersistChannelEdits(RdpChannel? channel, (int Width, int Height)? resolution)
    {
        if (channel is not null)
        {
            channel.Sanitize(Config.Rdp.Channels.IndexOf(channel) + 1);
        }

        var saved = channel is not null && resolution is { } size
            ? TrySaveChannelResolution(channel, size)
            : SaveConfig();
        RefreshChannelScopes();
        OnPropertyChanged(nameof(Channels));
        return saved;
    }

    /// <summary>完整保存：轻量落盘 + 重跑该通道预检 + 记一条日志（对应界面上的「保存通道设置」按钮）。</summary>
    internal bool SaveChannelEdits(RdpChannel channel, (int Width, int Height)? resolution)
    {
        if (!ReferenceEquals(channel, _selectedChannel) || !Config.Rdp.Channels.Contains(channel)
            || !PersistChannelEdits(channel, resolution))
        {
            return false;
        }

        RefreshChannelReadiness();
        AppendLog($"[会话通道] 通道配置已保存（当前：{channel.DisplayName}）。");
        return true;
    }

    public IReadOnlyList<KeyValuePair<string, string>> ChannelResolutionItems => RdpResolutions.ChannelItems;

    /// <summary>下拉框用的分辨率档位；选中「自适应」时写 0 回配置。</summary>
    public string RdpResolutionKey
    {
        get => RdpResolutions.ToValue(RdpSettings.DesktopWidth, RdpSettings.DesktopHeight);
        set
        {
            if (string.Equals(RdpResolutionKey, value, StringComparison.Ordinal))
            {
                return;
            }

            var (width, height) = RdpResolutions.Parse(value);
            RdpSettings.DesktopWidth = width;
            RdpSettings.DesktopHeight = height;

            OnPropertyChanged();
            OnPropertyChanged(nameof(RdpResolutionLabel));

            AppendLog(width > 0 && height > 0
                ? $"远程桌面分辨率已设为 {width} × {height}（下次连接时生效）。"
                : "远程桌面分辨率已设为自动（按系统默认窗口尺寸）。");
        }
    }

    /// <summary>界面上显示的分辨率文案。</summary>
    public string RdpResolutionLabel => RdpResolutions.Label(RdpSettings.DesktopWidth, RdpSettings.DesktopHeight);

    /// <summary>内嵌画面回报连接状态（连上 / 登录完成 / 断开）时同步到进度区与日志。</summary>
    public void ReportRdpStatus(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        RdpStatusText = text;
        AppendLog($"[远程桌面] {text}");

    }

    /// <summary>
    /// 只为**某条通道**建立连接（不下发任何任务）—— 通道页上「连接到这条通道」按钮走这里。
    ///
    /// 内嵌模式：画面挂进该通道页的「内嵌画面」区；
    /// 独立窗口模式：画面在系统自带的 mstsc 窗口里，这里退化为常规连接入口。
    /// </summary>
    public void ConnectChannelSurface(string channelId) => _ = ConnectChannelSurfaceGuardedAsync(channelId);

    private async Task ConnectChannelSurfaceGuardedAsync(string channelId)
    {
        if (IsRdpBusy) return;
        if (!(IsEmbeddedMode && HasSurface(channelId))
            && !await ConfirmSingleSessionBeforeConnectAsync($"通道「{channelId}」")) return;
        await ConnectChannelsSurfaceNowAsync(new[] { channelId });
    }

    // 批量连接一次检查全部目标，窗口确认由调用方统一完成。
    public async Task ConnectChannelsSurfaceNowAsync(IReadOnlyList<string> channelIds)
    {
        RdpChannel[] channels = Array.Empty<RdpChannel>();
        await RunOnUiThreadAsync(() =>
        {
            channels = channelIds.Select(id => Config.Rdp.Channels.FirstOrDefault(channel =>
                string.Equals(channel.Id, id, StringComparison.OrdinalIgnoreCase)))
                .OfType<RdpChannel>().ToArray();
            if (channels.Length != channelIds.Count) AppendLog("找不到要连接的会话通道（可能已被删除）。");
        });
        if (channels.Length != channelIds.Count || !await EnsureChannelAgentsAsync(channels)) return;
        await RunOnUiThreadAsync(() =>
        {
            if (IsRdpBusy || channels.Any(channel => !Config.Rdp.Channels.Contains(channel))) return;
            foreach (var channel in channels) ConnectChannelSurfaceCore(channel);
        });
    }

    private void ConnectChannelSurfaceCore(RdpChannel channel, bool closeExistingMstscax = true)
    {
        var channelId = channel.Id;
        if (!closeExistingMstscax && !IsEmbeddedMode) return;
        // 会话通道的主入口（「连接通道」「连接全部」都走这里）。
        // 独立窗口模式会在下面再进 ConnectSurfaceNow，那里也会通知一次 ——
        // 调度器按状态机合并，重复通知只会重置 18 秒，不会叠加执行。
        NotifyUuFixRelevantAction("连接通道");

        if (UsesMstscaxMode)
        {
            if (!StartMstscaxChannel(channel.Id, App.MainWindow?.NativeHandle ?? IntPtr.Zero, _mstscaxConnectWidth, _mstscaxConnectHeight, out var mstscaxMessage))
            {
                AppendSurfaceLog(channel.Id, $"mstscax 连接失败：{mstscaxMessage}");
                _ = DialogHelper.ShowMessageAsync("mstscax 连接失败", mstscaxMessage);
            }
            return;
        }

        if (!UsesMstscaxMode && _channelMstscax.ContainsKey(channelId))
        {
            if (!closeExistingMstscax)
            {
                AppendSurfaceLog(channelId, "画面连接已更换，本次不重新连接。");
                return;
            }
            // 已切换到非 mstscax 连接方式：先彻底收掉该通道残留的 mstscax-host 子进程，
            // 避免旧宿主被新会话顶掉后仍长期驻留后台。
            CloseMstscaxChannel(channelId);
        }

        if (!IsEmbeddedMode && !UsesMstscaxMode)
        {
            // 用 Now 版：单会话策略已经在外面问过了，别再弹第二次。
            ConnectSurfaceNow(channel);
            return;
        }

        // M6：内嵌画面按通道分家 —— 每条通道各有各的 client，可以同时连、同时显示。
        if (HasSurface(channelId))
        {
            AppendSurfaceLog(channelId, "内嵌画面已连接，直接复用。");
            return;
        }

        if (TryStartEmbeddedConnect(
                channelId,
                channel.Host,
                channel.User,
                channel.DesktopWidth,
                channel.DesktopHeight,
                out var message))
        {
            AppendSurfaceLog(channelId, "正在建立内嵌画面连接…");
            return;
        }

        AppendSurfaceLog(channelId, $"内嵌连接失败：{message}");
        _ = DialogHelper.ShowMessageAsync("连接失败", message);
    }

    /// <summary>
    /// 连接前的统一闸门：确认「同一账户只保留一条会话」（fSingleSessionPerUser=1）。
    ///
    /// <para>为什么连接前要问这一句：这个值是 0 时，每连一次都会新建一条会话、
    /// 旧会话留成「已断开」，同一账户越攒越多 —— 任务派发也就没法确定该落到哪一条
    /// （真机现场：RDP Wrapper 安装时把策略键里的这一项写成了 0）。
    /// 值已经是 1 就什么都不问，直接连。</para>
    ///
    /// <para>只问一次、由用户决定：选「坚持连接」就照原样连，不改系统。</para>
    /// </summary>
    /// <param name="scope">弹窗里说明"是哪一次连接"用（通道名 / 批量 / 设置页）。</param>
    /// <returns>true = 继续连接（永远为 true，保留返回值便于将来加入"取消"）。</returns>
    public async Task<bool> ConfirmSingleSessionBeforeConnectAsync(string scope)
    {
        var correlation = Guid.NewGuid().ToString("N")[..12];
        var state = RdpSingleSessionPolicy.Read(correlation);

        if (state.Proven)
        {
            return true;
        }

        if (state.Status == SingleSessionPolicyStatus.ReadFailed)
        {
            FailureLog.Write("rdp-session-policy.connect-unverified", correlation: correlation, level: FailureLog.Level.Warning);
            // 读不到就不拦：既不能证明有问题，也不该凭空打断用户
            AppendLog($"[连接前检查] 读不到 {RdpSingleSessionPolicy.ValueName}（{state.Error}），本次不做提示。");
            return true;
        }

        var current = state.Effective is int value ? value.ToString() : "未设置";
        var result = await DialogHelper.ShowMessageAsync(
            "同一账户可能被开出多条会话",
            $"{scope} 连接前检查到：{RdpSingleSessionPolicy.ValueName} 的生效值为 {current}"
            + $"（{state.Detail}）。\n\n"
            + "这一项控制「同一账户是否只保留一条远程桌面会话」。为 0 / 未设置时，"
            + "每次连接都会新建一条会话，旧会话留在「已断开」，于是同一个账户会越攒越多会话，"
            + "任务也就无法确定该交给哪一条。\n\n"
            + "建议改为 1（同一账户只保留一条会话）。改动会记录到 "
            + $"{RdpSingleSessionPolicy.LedgerPath}；若该值由域策略下发，会在策略刷新时被改回。",
            closeText: "坚持连接",
            primaryText: "修改为 1 并连接");

        if (result != Microsoft.UI.Xaml.Controls.ContentDialogResult.Primary)
        {
            AppendLog($"[连接前检查] 生效值 {current}，用户选择坚持连接（未修改策略）。");
            return true;
        }

        var change = RdpSingleSessionPolicy.Enable(correlation);
        AppendLog($"[连接前检查] {change.Message}");

        if (change.Ok)
        {
            // 注册表值对"新建会话"生效；万一服务端把它缓存在内存里，重启 TermService 才会读到新值。
            // 这里只提示，不自动重启 —— 重启会打断所有远程会话。
            AppendLog("[连接前检查] 该值对之后的连接生效；若这次仍然新建了会话，"
                      + "请重启「远程桌面服务（TermService）」后再试一次。");
        }
        else
        {
            AppendLog("[连接前检查] ⚠ 修改没有成功，仍按「坚持连接」继续；这条连接可能又会新建一条会话。");
        }

        return true;
    }

    /// <summary>「连接目标账户」按钮是否可用。</summary>
    public bool CanConnectSurface => !IsRdpBusy;

    /// <summary>
    /// 只建立远程桌面会话（独立 mstsc 窗口），不下发任何任务。
    /// 目标账户在本机已经登录着的话直接复用，不再新建连接。
    /// </summary>
    public void ConnectSurface() => _ = ConnectSurfaceGuardedAsync();

    /// <summary>
    /// <see cref="ConnectSurface"/> 的前置检查版本：先确认单会话策略，再走原流程。
    /// 所有界面入口都走这里，避免某一条路漏掉检查。
    /// </summary>
    private async Task ConnectSurfaceGuardedAsync()
    {
        if (IsRdpBusy)
        {
            return;
        }

        if (!await ConfirmSingleSessionBeforeConnectAsync("「连接目标账户」"))
        {
            return;
        }

        RdpChannel target = null!;
        await RunOnUiThreadAsync(() => { target = ChannelFromSettings(); });
        if (!await EnsureChannelAgentsAsync(new[] { target })) return;
        await RunOnUiThreadAsync(() =>
        {
            if (GetAgentTarget(target) == GetAgentTarget(ChannelFromSettings())) ConnectSurfaceNow(null);
        });
    }

    private void ConnectSurfaceNow(RdpChannel? channel)
    {
        if (IsRdpBusy)
        {
            return;
        }

        var host = RdpTargets.Normalize(channel?.Host ?? RdpSettings.TargetHost);
        var user = channel?.User ?? RdpSettings.TargetUser;
        var isLocal = RdpTargets.IsLocal(host);

        if (!isLocal)
        {
            ConnectSurfaceNowCore(channel, host, user, isLocal, null, false);
            return;
        }

        // 连接前要确认账户存在、顺带看有没有可复用会话。CheckReadiness 里有
        // net user / schtasks，TryGetReusableSession 与 EnumerateSessions 走 WTS，
        // 同步跑会把「连接」按钮冻住一秒。全部丢线程池，结果搬回 UI 线程再继续。
        var credentialSaved = channel?.CredentialSaved ?? RdpSettings.CredentialSaved;
        var bridgePath = channel?.BridgePath ?? RdpSettings.BridgePath;
        var pendingKey = channel is null ? CalendarChannelTargetKey(ChannelFromSettings()) : CalendarChannelTargetKey(channel);
        if (!_independentConnectPending.Add(pendingKey)) return;
        _ = CheckUserThenConnectAsync(channel, host, user, isLocal, credentialSaved, bridgePath, pendingKey);
    }

    private async Task CheckUserThenConnectAsync(
        RdpChannel? channel, string host, string user, bool isLocal,
        bool credentialSaved, string? bridgePath, string pendingKey)
    {
        var exists = true;
        RdpSessionInfo? reusable = null;
        var singleActive = false;

        try
        {
            (exists, reusable, singleActive) = await Task.Run(() =>
            {
                var ready = RdpSessionService.CheckReadiness(host, user, credentialSaved, bridgePath);
                RdpSessionInfo? found = null;
                var single = false;
                if (ready.UserExists && RdpSessionService.TryGetReusableSession(user, out found) && found is not null)
                {
                    single = RdpSessionService.EnumerateSessions().Count(s =>
                        s.IsActive && string.Equals(s.UserName, user, StringComparison.OrdinalIgnoreCase)) == 1;
                }
                return (ready.UserExists, found, single);
            });
        }
        catch (Exception ex)
        {
            FailureLog.Write("rdp-session.before-connect", ex, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            // 检查失败不拦连接：后续连接步骤会报出真实错误，假拦只会让用户卡在原地。
            AppendLog($"[远程桌面] 连接前检查失败：{ex.Message}");
        }

        if (!EnqueueUi(() =>
        {
            try
            {
                if (!exists)
                {
                    _ = DialogHelper.ShowMessageAsync("无法连接",
                        $"本机不存在账户「{user}」。\n请先在 Windows 里创建该账户，再回到这里连接。");
                    return;
                }
                ConnectSurfaceNowCore(channel, host, user, isLocal, reusable, singleActive);
            }
            finally { _independentConnectPending.Remove(pendingKey); }
        }, channel?.Id, "connect-surface-after-preflight"))
            _independentConnectPending.Remove(pendingKey);
    }

    private void ConnectSurfaceNowCore(
        RdpChannel? channel, string host, string user, bool isLocal,
        RdpSessionInfo? reusable, bool singleActive)
    {
        NotifyUuFixRelevantAction("连接通道");

        IsRdpBusy = true;
        RdpStatusText = "正在连接目标会话…";

        try
        {
            // 内嵌模式：不管会话是否已存在都直接连 —— FreeRDP 重连会接回同一会话，
            // 画面嵌进Yomori窗口。mstsc 的「避免重复连接接管桌面」短路在这里没有意义：
            // 不连上就看不到画面。
            if (IsEmbeddedMode)
            {
                // 已有内嵌连接：直接复用（页面切换回来时点「连接预览」走到这里，不重复连）
                if (HasSurface(string.Empty))
                {
                    RdpStatusText = "内嵌画面已连接（复用现有连接）";
                    AppendLog("[内嵌] 已有内嵌连接，直接复用。");
                    RefreshRdpReadiness();
                    return;
                }

                RdpStatusText = "内嵌连接中…";
                var (embedWidth, embedHeight) = RdpResolutionSize();
                // 空 channelId = 设置页这条不属于任何会话通道的入口
                if (TryStartEmbeddedConnect(string.Empty, host, user, embedWidth, embedHeight, out var embedMessage))
                {
                    Services.TelemetryService.RecordRdpConnect();
                    AppendLog("内嵌模式下画面显示在下方「内嵌画面」卡片里，不需要打开独立远程桌面窗口。");
                    RefreshRdpReadiness();
                    return;
                }
                RdpStatusText = "连接失败";
                AppendLog($"[内嵌] {embedMessage}");
                _ = DialogHelper.ShowMessageAsync("连接失败", embedMessage);
                return;
            }

            // mstscax：设置页 / 通道页这条「连接目标账户」入口没有通道归属，
            // 而 mstscax 的画面必须挂在某一格的锚点上 —— 直接拒绝，别让它掉进
            // 下面的 mstsc 分支真去开一个独立窗口（那正是用户报的「明明选了内嵌控件
            // 却弹出独立远程桌面窗口」）。
            if (UsesMstscaxMode && channel is null)
            {
                RdpStatusText = "请在通道页连接";
                AppendLog("[mstscax] 这条入口不属于任何通道；内嵌控件画面要挂在具体某一路上，请到该通道的页面里点「连接」。");
                RefreshRdpReadiness();
                return;
            }

            // 已经登录着就不用再连了 —— 客户端版再连一次只会把那个桌面接管过来，
            // 当前桌面反而被锁定。这里直接当成"已连接"处理。
            if (isLocal && reusable is not null)
            {
                if (channel is not null && singleActive)
                {
                    RegisterChannelMstsc(channel, RdpTargets.Normalize(host), reusable.Id);
                }
                var label = $"账户「{user}」已经登录（会话 {reusable.Id}，{reusable.StateText}）";
                RdpStatusText = $"{label}，已复用现有会话";
                AppendLog($"[远程桌面] {label}，本次不再新建连接。");
                AppendLog("[远程桌面] Windows 客户端版同时只允许一个交互式会话，重复连接会顶掉你正在使用的那个桌面。");
                RefreshRdpReadiness();
                return;
            }

            var (width, height) = channel is null ? RdpResolutionSize() : (channel.DesktopWidth, channel.DesktopHeight);
            var started = channel is null
                ? StartSettingsMstsc(host, out var message, width, height)
                : StartChannelMstsc(channel, host, out message);
            if (!started)
            {
                RdpStatusText = "连接失败";
                AppendLog($"[远程桌面] 连接失败：{message}");
                _ = DialogHelper.ShowMessageAsync("连接失败", message);
                return;
            }

            AppendLog($"[远程桌面] {message}");
            AppendLog("已打开远程桌面窗口。可以先在那里确认登录成功，再回到这里点「开始执行」下发任务。");
            RefreshRdpReadiness();
        }
        finally
        {
            IsRdpBusy = false;
        }
    }

    private readonly Dictionary<string, (string Host, string User, MstscClientIdentity Client, long ConnectStartedAt)> _channelMstsc
        = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IMstscaxSurface> _channelMstscax
        = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, object> _channelMstscaxLocks
        = new(StringComparer.OrdinalIgnoreCase);

    private object GetChannelMstscaxLock(string channelId)
        => _channelMstscaxLocks.GetOrAdd(channelId ?? string.Empty, static _ => new object());

    private void RequestSurfaceRefresh() => Post(() => SurfaceRefreshRequested?.Invoke());

    /// <summary>
    /// 诊断开关：<c>--mstscax-inproc</c> 退回进程内承载。
    ///
    /// <para>默认走独立宿主进程。同一进程并存两个 mstscax 会让控件的渲染线程跳到空指针
    /// （2026-11-29 两份转储栈逐帧一致，<c>rip=0</c>），单实例则稳定；此开关只用于对照排查。</para>
    /// </summary>
    private static readonly bool s_mstscaxInProc =
        Array.Exists(Environment.GetCommandLineArgs(),
            a => string.Equals(a, "--mstscax-inproc", StringComparison.OrdinalIgnoreCase));

    private int _mstscaxConnectWidth;
    private int _mstscaxConnectHeight;

    public void ConnectChannelSurface(string channelId, int width, int height)
    {
        _mstscaxConnectWidth = width;
        _mstscaxConnectHeight = height;
        ConnectChannelSurface(channelId);
    }

    private IMstscaxSurface? GetOrCreateMstscaxSurface(string channelId, IntPtr parentHwnd, int width, int height, out string error)
    {
        error = string.Empty;

        if (_channelMstscax.TryGetValue(channelId, out var existing))
        {
            // 画面已失效（宿主进程崩溃、或连接失败）：丢掉重来，否则永远是个死实例，
            // 页面怎么点都连不上 —— 这条路径在宿主崩溃后是唯一的恢复入口。
            // 连接方式在「原生子窗口 ↔ 纹理」之间切换过：同一个通道的承载形态必须跟着换，
            // 否则画面会继续挂在旧形态上（纹理模式拿到零捕获句柄，或者反过来把隐身窗口
            // 摆进布局里）。发现形态不符就丢掉重建。
            if (existing.IsCapturePresentation != IsMstscaxCaptureMode)
            {
                AppendLog($"[mstscax] 通道「{channelId}」的连接方式已切换，重建画面承载。");
                DisposeCaptureSession(channelId);
                try { existing.Dispose(); }
                catch (Exception disposeError) { FailureLog.Write("mstscax.replace-surface-on-mode-change", disposeError, channelId); }
                _channelMstscax.TryRemove(channelId, out _);
                _mstscaxTargets.TryRemove(channelId, out _);
                _surfaceFreezeCache.Forget(channelId);
            }
            else if (existing.State == MstscaxSurfaceState.Failed)
            {
                AppendLog($"[mstscax] 通道「{channelId}」画面已失效（{existing.LastError}），重新创建承载。");
                // 捕获会话钉在旧宿主句柄上，必须一起丢掉，否则重建后仍抓一个已销毁的窗口。
                DisposeCaptureSession(channelId);
                _channelMstscax.TryRemove(channelId, out _);
                _mstscaxTargets.TryRemove(channelId, out _);
                _surfaceFreezeCache.Forget(channelId);
                try { existing.Dispose(); }
                catch (Exception disposeError) { FailureLog.Write("mstscax.replace-failed-surface", disposeError, channelId); }
            }
            else
            {
                return existing;
            }
        }

        if (parentHwnd == IntPtr.Zero || width <= 0 || height <= 0) { error = "有效画面区域尺寸尚未就绪。"; return null; }

        // 纹理模式的宿主必须是独立顶层窗口（WGC 按 HWND 捕获），
        // 所以只有「非纹理 + 诊断开关 --mstscax-inproc」才走进程内承载。
        var capture = IsMstscaxCaptureMode;
        IMstscaxSurface surface = s_mstscaxInProc && !capture
            ? new MstscaxSurface(channelId)
            : new RemoteMstscaxSurface(channelId, capture);

        var hostOk = surface is MstscaxSurface inProc
            ? inProc.CreateHost(width, height, parentHwnd,
                capture ? MstscaxPresentation.CaptureTopLevel : MstscaxPresentation.ChildWindow, AppendLog)
            : surface.CreateHost(width, height, parentHwnd, AppendLog);

        if (!hostOk)
        {
            error = surface.LastError;
            surface.Dispose();
            return null;
        }

        // 连上之后补一次静音：音频会话要等媒体流建立才存在，
        // 连接前无法施加，配置里的静音状态只能在这时候补。
        surface.Connected += () =>
        {
            _workingSetTrimScheduler.NotifyConnected("内嵌 ActiveX 已连接",
                () => ReferenceEquals(GetMstscaxSurface(channelId), surface));
            EnqueueUi(() => ApplyPendingMute(channelId), channelId, "apply-surface-mute");
        };

        surface.LoginCompleted += () =>
            EnqueueUi(() =>
            {
                if (!ReferenceEquals(GetMstscaxSurface(channelId), surface)) return;
                AppendLog($"[mstscax] 通道「{channelId}」已收到远程登录完成事件。");
                SurfaceRefreshRequested?.Invoke();
            }, channelId, "surface-login-completed");

        // 断开/失败要立刻通知界面：否则状态文本变了、宿主窗口还留在原地显示白底，
        // 要等下一次布局同步（1 秒）才会收起来。
        surface.Disconnected += reason =>
            EnqueueUi(() =>
            {
                _surfaceFreezeCache.Prune(channelId, CurrentFreezeIdentity);
                AppendLog($"[mstscax] 通道「{channelId}」{reason}");
                SurfaceRefreshRequested?.Invoke();
            }, channelId, "surface-disconnected");

        _channelMstscax[channelId] = surface;
        return surface;
    }

    /// <summary>
    /// 把配置里记录的「静音」状态显式同步到该通道宿主（含取消静音）。
    ///
    /// <para>所有宿主与主控共用 <c>Yomori.exe</c> 路径，Windows 会按路径持久化默认会话的静音位：
    /// 即使本通道未静音，也必须显式下发 <c>false</c>，防止继承另一条静音通道写入的历史静音状态。
    /// 宿主刚连上时音频会话往往还没建立，所以两秒后再按最新配置补一次。</para>
    /// </summary>
    private void ApplyPendingMute(string channelId)
    {
        var desiredMuted = SurfaceChannelPreference(channelId)?.LocalMuted == true;
        var surface = GetMstscaxSurface(channelId);
        if (surface is null) return;

        if (surface.SetLocalMuted(desiredMuted, AppendLog)) return;

        _ = Task.Delay(TimeSpan.FromSeconds(2)).ContinueWith(_ =>
            EnqueueUi(() =>
            {
                var latestMuted = SurfaceChannelPreference(channelId)?.LocalMuted == true;
                GetMstscaxSurface(channelId)?.SetLocalMuted(latestMuted, AppendLog);
            }, channelId, "retry-surface-mute"));
    }
    public void SyncMstscaxBounds(string channelId, IntPtr parentHwnd,
        int x, int y, int width, int height, bool visible)
    {
        SetMstscaxBounds(channelId, parentHwnd, x, y, width, height, visible);
    }

    public void SetMstscaxBounds(string channelId, IntPtr parentHwnd,
        int x, int y, int width, int height, bool visible)
    {
        // 纹理模式的宿主是固定位置的隐身顶层窗口：不跟随布局，也不能被隐藏。
        if (IsMstscaxCaptureMode || _mstscaxFullScreenInput.ContainsKey(channelId)) return;

        if (!_channelMstscax.TryGetValue(channelId, out var surface))
        {
            // 布局只负责摆位置，**不创建会话**：surface 由 StartMstscaxChannel 建立。
            // 否则页面一加载就建出一个空控件，黑底盖住「连接到这条通道」的占位。
            return;
        }

        // 弹窗期间一律不显示。
        //
        // 闸门已经把窗口藏起来了，但页面的布局同步（1 Hz 定时器 / 状态刷新）还在跑，
        // 它会照着「锚点有尺寸就显示」的规则把窗口又摆回来，正好压在对话框上 ——
        // 这就是「对话框还是被画面压住」的真正原因。
        if (visible && MstscaxVisibilityGate.IsSuspended)
        {
            visible = false;
        }

        // 只有**明确断开 / 失败**的会话才隐藏。
        //
        // 原生子窗口不随会话状态变化：远端用户注销、连接失败之后，控件会留一片白底，
        // 而它压在 XAML 之上（airspace），页面上的「连接到这条通道」占位根本盖不住它。
        //
        // ⚠️ 不能把 Hosting 也拦掉：宿主在拿到 bounds(visible=true) 之前不会发起连接，
        // 而那时状态正是 Hosting —— 拦掉就成了互相等待，表现为「点了连接没画面」。
        if (visible && surface.State is MstscaxSurfaceState.Disconnected or MstscaxSurfaceState.Failed)
        {
            visible = false;
        }

        // 按远端桌面比例等比内缩：直接把宿主铺满锚点会让 SmartSizing **拉伸**画面
        // （格子 / 画面区的宽高比一般不是远端比例），表现为「画面变形铺满」。
        // 先算等比矩形再居中，多出来的部分由 XAML 的黑底充当 letterbox。
        if (visible)
        {
            (x, y, width, height) = FitMstscaxAspect(channelId, x, y, width, height);
        }

        surface.SetWindowBounds(x, y, width, height, visible);
    }

    /// <summary>
    /// 把锚点矩形按该通道的远端分辨率做等比内缩并居中。
    /// 远端尺寸取不到（通道已删除等）时原样返回，不做猜测。
    /// </summary>
    private (int X, int Y, int Width, int Height) FitMstscaxAspect(
        string channelId, int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return (x, y, width, height);
        }

        var channel = Config.Rdp.Channels.FirstOrDefault(c =>
            string.Equals(c.Id, channelId, StringComparison.OrdinalIgnoreCase));
        var remoteWidth = channel?.DesktopWidth ?? 0;
        var remoteHeight = channel?.DesktopHeight ?? 0;
        if (remoteWidth <= 0 || remoteHeight <= 0)
        {
            return (x, y, width, height);
        }

        var scale = Math.Min((double)width / remoteWidth, (double)height / remoteHeight);
        var fitWidth = Math.Max(1, (int)Math.Round(remoteWidth * scale));
        var fitHeight = Math.Max(1, (int)Math.Round(remoteHeight * scale));
        return (x + (width - fitWidth) / 2, y + (height - fitHeight) / 2, fitWidth, fitHeight);
    }

    private bool StartMstscaxChannel(string channelId, IntPtr parentHwnd, int width, int height, out string message,
        int desktopWidthOverride = 0, int desktopHeightOverride = 0)
    {
        message = string.Empty;
        var channel = channelId == "__settings__"
            ? ChannelFromSettings()
            : Config.Rdp.Channels.FirstOrDefault(item =>
                string.Equals(item.Id, channelId, StringComparison.OrdinalIgnoreCase));
        if (channel is null)
        {
            message = "找不到会话通道配置。";
            return false;
        }

        // 批量任务入口可能尚无页面矩形：使用目标分辨率创建有效原生窗口，
        // 页面加载后 bounds timer 再移动/缩放至实际可见锚点。
        if (width <= 0) width = Math.Max(1, channel.DesktopWidth);
        if (height <= 0) height = Math.Max(1, channel.DesktopHeight);

        var password = RdpSessionService.TryLoadPassword(channel.Host, channel.User);
        if (string.IsNullOrEmpty(password))
        {
            message = $"通道「{channel.DisplayName}」尚未保存此账户的凭据，请先保存用户名和密码。";
            return false;
        }

        lock (GetChannelMstscaxLock(channelId))
        {
            var surface = GetOrCreateMstscaxSurface(channelId, parentHwnd, width, height, out message);
            if (surface is null) return false;
            if (surface.State is MstscaxSurfaceState.Connecting or MstscaxSurfaceState.Connected) return true;

            var (address, port) = RdpSessionService.SplitHostPort(RdpTargets.Normalize(channel.Host));
            var connectAddress = RdpTargets.ForMstscClient(address);
            if (!string.Equals(connectAddress, address, StringComparison.OrdinalIgnoreCase))
            {
                AppendLog($"[mstscax] 目标 {address} 直接自连会被 Windows 拒绝，改用同段环回 {connectAddress} 连接。");
                address = connectAddress;
            }
            var userName = channel.User.Trim();
            var slash = userName.LastIndexOf('\\');
            var domain = slash > 0 ? userName[..slash] : string.Empty;
            if (slash > 0) userName = userName[(slash + 1)..];

            if (!surface.Configure(new MstscaxConnectOptions
                {
                    Server = address,
                    Port = port > 0 ? port : 3389,
                    UserName = userName,
                    Domain = domain,
                    Password = password,
                    // 全屏 / 退出全屏时按目标显示区域重连，走 override；平时用通道配置的分辨率
                    DesktopWidth = desktopWidthOverride > 0 ? desktopWidthOverride : channel.DesktopWidth,
                    DesktopHeight = desktopHeightOverride > 0 ? desktopHeightOverride : channel.DesktopHeight,
                    SmartSizing = true,
                }, AppendLog))
            {
                message = surface.LastError;
                return false;
            }

            _mstscaxTargets[channelId] = new(RdpTargets.Normalize(channel.Host), channel.User.Trim(), surface,
                DateTime.UtcNow.ToFileTimeUtc());
            _surfaceFreezeCache.Prune(channelId, CurrentFreezeIdentity);
            if (!surface.Connect(AppendLog))
            {
                _mstscaxTargets.TryRemove(channelId, out _);
                _surfaceFreezeCache.Forget(channelId);
                message = surface.LastError;
                return false;
            }

            // 这条通道上次是「锁定输入」状态 → 连上就恢复锁定。
            // 用户预期的是「锁定跨重连保留」，不能因为掉线重连把锁悄悄解开。
            // 一并算上布局强制锁（这一格此刻可能是缩略画面）。
            ApplyMstscaxInputGate(channelId);

            AppendLog($"[mstscax] 已为通道「{channel.DisplayName}」发起 ActiveX 连接 {address}:{(port > 0 ? port : 3389)} / {userName}。");
        }

        // 立刻让页面重新布局一次（切回 UI 线程，避免后台并行启动通道时跨线程触碰 XAML）
        RequestSurfaceRefresh();
        return true;
    }

    public IMstscaxSurface? GetMstscaxSurface(string channelId)
        => _channelMstscax.TryGetValue(channelId, out var surface) ? surface : null;

    // ---------------- 纹理模式的捕获会话（一通道一源一活动视图） ----------------

    /// <summary>通道 → WGC 捕获会话。只有纹理模式会往里放东西。</summary>
    private readonly ConcurrentDictionary<string, MstscaxCaptureSession> _channelCapture
        = new(StringComparer.OrdinalIgnoreCase);

    // 同一个宿主可能被通道页、多画面页和独立窗口依次展示，只询问一次。
    private readonly ConditionalWeakTable<IMstscaxSurface, object> _shownFreeRdpFallback = new();
    private bool _freeRdpFallbackDialogOpen;

    internal async Task OfferFreeRdpFallbackAsync(string channelId, MstscaxCaptureSession failedSession,
        SurfaceMountToken failedMount, ConnectedSurfaceTarget target, Func<bool> viewStillCurrent)
    {
        if (target.Connection is not IMstscaxSurface surface) return;
        if (_freeRdpFallbackDialogOpen || !failedSession.IsForSurface(surface) || !IsCurrentFailure() ||
            _shownFreeRdpFallback.TryGetValue(surface, out _)) return;

        var channel = RdpSettings.Channels.FirstOrDefault(channel =>
            string.Equals(channel.Id, channelId, StringComparison.OrdinalIgnoreCase));
        if (channel is null || !MatchesConfiguredTarget(channel)) return;

        _shownFreeRdpFallback.Add(surface, new object());
        _freeRdpFallbackDialogOpen = true;
        failedSession.MarkFallbackOutcome(failedMount, SurfaceFallbackState.Offered);
        try
        {
            var result = await DialogHelper.ShowMessageAsync(
                "纹理画面连续启动失败",
                $"通道「{channel.DisplayName}」的 mstscax 纹理画面多次启动失败。建议使用 FreeRDP 内嵌。" +
                "确认后将修改全局连接方式，并重新连接此通道。",
                closeText: "取消", primaryText: "切换并重连");

            await RunOnUiThreadAsync(() =>
            {
                if (result != ContentDialogResult.Primary)
                {
                    failedSession.MarkFallbackOutcome(failedMount, SurfaceFallbackState.Declined);
                    FailureLog.Write("mstscax-capture.fallback-declined", correlation: channelId, level: FailureLog.Level.Info);
                    return;
                }
                if (!IsCurrentFailure() || !RdpSettings.Channels.Contains(channel) || !MatchesConfiguredTarget(channel))
                {
                    failedSession.MarkFallbackOutcome(failedMount, SurfaceFallbackState.Unavailable);
                    FailureLog.Write("mstscax-capture.fallback-target-changed", correlation: channelId, level: FailureLog.Level.Info);
                    return;
                }

                if (!ConfigSaveCoordinator.TrySaveAnnouncedEdit("mstscax-capture.fallback", Guid.NewGuid().ToString("N"),
                    () => RdpSettings.ClientMode = ClientModes.Embedded,
                    () => RdpSettings.ClientMode = ClientModes.MstscaxCapture).Succeeded)
                {
                    failedSession.MarkFallbackOutcome(failedMount, SurfaceFallbackState.Unavailable);
                    FailureLog.Write("mstscax-capture.fallback-save-mode", correlation: channelId);
                    return;
                }

                // A concurrent target replacement during persistence must not be closed by this old offer.
                if (!IsEmbeddedMode || !RdpSettings.Channels.Contains(channel) || !MatchesConfiguredTarget(channel) ||
                    !TryCloseMstscaxChannel(channelId, target))
                {
                    failedSession.MarkFallbackOutcome(failedMount, SurfaceFallbackState.Unavailable);
                    AppendSurfaceLog(channelId, "已保存 FreeRDP 连接方式，但原画面连接已更换，本次不重新连接。");
                    return;
                }
                failedSession.MarkFallbackOutcome(failedMount, SurfaceFallbackState.Accepted);
                AppendSurfaceLog(channelId, "已切换为 FreeRDP 内嵌，正在重新连接此通道。");
                ConnectChannelSurfaceCore(channel, closeExistingMstscax: false);
            });
        }
        catch (Exception ex)
        {
            failedSession.MarkFallbackOutcome(failedMount, SurfaceFallbackState.Unavailable);
            FailureLog.Write("mstscax-capture.fallback-dialog", ex, channelId);
            AppendSurfaceLog(channelId, $"处理 FreeRDP 切换提示失败：{ex.Message}");
        }
        finally
        {
            _freeRdpFallbackDialogOpen = false;
        }

        bool IsCurrentFailure() => IsMstscaxCaptureMode && viewStillCurrent() &&
            GetConnectedSurfaceTarget(channelId) == target &&
            failedSession.IsCurrentFallbackFailure(failedMount, surface.CaptureHwnd) &&
            (!_channelCapture.TryGetValue(channelId, out var current) ||
                (ReferenceEquals(current, failedSession) && !current.IsRunning));

        bool MatchesConfiguredTarget(RdpChannel configured) =>
            string.Equals(RdpTargets.Normalize(configured.Host), target.Host, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(configured.User.Trim(), target.User, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 取（必要时创建）某通道的捕获会话。
    ///
    /// <para>返回 null = 这一路还不是纹理模式，或者宿主尚未上报可捕获的顶层窗口。</para>
    /// <para><b>只建会话、不绑视图</b>：视图（SwapChainPanel）由页面/格子在自己 Attach 时
    /// 交给会话，切页/换格不会破坏连接。</para>
    /// </summary>
    public MstscaxCaptureSession? GetOrCreateCaptureSession(string channelId)
    {
        if (!IsMstscaxCaptureMode || string.IsNullOrEmpty(channelId)) return null;

        var surface = GetMstscaxSurface(channelId);
        if (surface is null || surface.CaptureHwnd == IntPtr.Zero) return null;

        if (_channelCapture.TryGetValue(channelId, out var existing))
        {
            if (existing.IsForSurface(surface)) return existing;
            DisposeCaptureSession(channelId, existing);
        }

        var session = new MstscaxCaptureSession(channelId, surface, _dispatcher, AppendLog);
        _channelCapture[channelId] = session;
        // 宿主可能在后台被移除或替换，不能把捕获钉在旧 HWND 上。
        if (ReferenceEquals(surface, GetMstscaxSurface(channelId))) return session;
        DisposeCaptureSession(channelId, session);
        return null;
    }

    public void DisposeCaptureSession(string channelId, MstscaxCaptureSession? expected = null)
    {
        if (expected is not null && !_channelCapture.TryRemove(new KeyValuePair<string, MstscaxCaptureSession>(channelId, expected))) return;
        if (expected is null && !_channelCapture.TryRemove(channelId, out expected)) return;
        var session = expected;
        Post(session.Dispose, channelId, "dispose-capture-session");
    }

    public void DisposeMstscaxSurface(string channelId)
    {
        DisposeCaptureSession(channelId);
        IMstscaxSurface? surface;
        lock (GetChannelMstscaxLock(channelId))
        {
            _channelMstscax.TryRemove(channelId, out surface);
            _mstscaxTargets.TryRemove(channelId, out _);
            _surfaceFreezeCache.Forget(channelId);
        }

        surface?.Dispose();
    }

    /// <summary>关闭窗口时释放主控侧 TCP 监听，避免端口被本进程占着。</summary>
    public void DisposeAgentSessions()
    {
        CancelCalendarDispatchConvergence("dispatch.calendar-convergence-dispose", releaseAll: true);
        _agentSessions.Dispose();
    }

    /// <summary>获取通道对应的会话代理 TCP 服务端（供本机回环 MCP 转发桌面截图与输入）。</summary>
    public AgentSessionServer? GetAgentServer(RdpChannel channel) => _agentSessions.GetOrCreate(channel, waitForClose: !_dispatcher.HasThreadAccess)?.Server;

    internal AgentSessionServer? FindExistingAgentServer(RdpChannel channel) => _agentSessions.FindExisting(channel)?.Server;

    internal AgentSessionServer? TryGetAgentServer(string? channelId)
    {
        if (string.IsNullOrEmpty(channelId)) return null;
        var channel = Config.Rdp.Channels.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, channelId, StringComparison.OrdinalIgnoreCase));
        return channel is null ? null : FindExistingAgentServer(channel);
    }

    /// <summary>供本机 MCP 无弹窗发起指定通道连接（不弹阻塞对话框，兼容全部四种远程连接方式）。</summary>
    public async Task<(bool Started, string Error)> ConnectChannelFromMcpAsync(string channelId)
    {
        RdpChannel? channel = null;
        await RunOnUiThreadAsync(() =>
        {
            channel = Config.Rdp.Channels.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, channelId, StringComparison.OrdinalIgnoreCase));
        });
        if (channel is null) return (false, $"找不到通道「{channelId}」");
        if (!await EnsureChannelAgentsAsync(new[] { channel }, allowInteractiveRepair: false))
            return (false, "MCP_AGENT_NOT_READY：请先调用 yomori_channel_agent(check)。");

        (bool Started, string Error) result = (false, "目标通道已改变或正在处理其他操作。");
        await RunOnUiThreadAsync(() =>
        {
            if (!IsRdpBusy && Config.Rdp.Channels.Contains(channel))
                result = (TryConnectChannelFromMcp(channelId, out var error), error);
        });
        return result;
    }

    private bool TryConnectChannelFromMcp(string channelId, out string error)
    {
        error = string.Empty;
        var channel = Config.Rdp.Channels.FirstOrDefault(c =>
            c is not null && string.Equals(c.Id, channelId, StringComparison.OrdinalIgnoreCase));
        if (channel is null)
        {
            error = $"找不到通道「{channelId}」";
            return false;
        }

        NotifyUuFixRelevantAction("MCP 连接通道");

        if (UsesMstscaxMode)
        {
            return StartMstscaxChannel(channel.Id, App.MainWindow?.NativeHandle ?? IntPtr.Zero, _mstscaxConnectWidth, _mstscaxConnectHeight, out error);
        }

        if (IsEmbeddedMode)
        {
            return HasSurface(channel.Id) || TryStartEmbeddedConnect(channel.Id, channel.Host, channel.User, channel.DesktopWidth, channel.DesktopHeight, out error);
        }

        ConnectSurfaceNow(channel);
        return true;
    }

    public void DisposeAllMstscaxSurfaces()
    {
        foreach (var channelId in _channelMstscax.Keys.ToArray()) DisposeMstscaxSurface(channelId);
    }

    /// <summary>弹窗即将弹出：把所有通道画面藏起来。</summary>
    private void SuspendAllMstscaxHosts()
    {
        // 模糊底图不在这里抓：页面本来就有 750ms 一拍的缓存帧（SurfaceFreezeCache），
        // 弹窗时直接拿那张铺上去即可，没必要再截一次屏。
        foreach (var surface in _channelMstscax.Values)
        {
            try { surface.SuspendForDialog(); }
            catch (Exception ex)
            {
                FailureLog.Write("mstscax-host.hide-surface", ex, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                AppendLog($"[mstscax] 隐藏画面失败：{ex.GetType().Name}");
            }
        }

        // 让页面把缓存帧铺上去：原生窗口已藏，XAML 这时才露得出来
        SurfaceRefreshRequested?.Invoke();
    }

    /// <summary>弹窗关闭：把画面放回原处。</summary>
    private void ResumeAllMstscaxHosts()
    {
        foreach (var surface in _channelMstscax.Values)
        {
            try { surface.ResumeFromDialog(); }
            catch (Exception ex)
            {
                FailureLog.Write("mstscax-host.resume-surface", ex, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                AppendLog($"[mstscax] 恢复画面失败：{ex.GetType().Name}");
            }
        }

        SurfaceRefreshRequested?.Invoke();
    }

    public void DisconnectMstscaxSurface(string channelId)
    {
        if (_channelMstscax.TryGetValue(channelId, out var surface)) surface.Disconnect(AppendLog);
        _surfaceFreezeCache.Prune(channelId, CurrentFreezeIdentity);
    }

    // ---------------- mstscax 画面操作（锁定 / 断开；全屏由页面自己编排） ----------------

    /// <summary>这条通道有没有可用的 mstscax 画面（宿主已建）。</summary>
    public bool HasMstscaxSession(string? channelId)
        => _channelMstscax.TryGetValue(channelId ?? string.Empty, out var surface)
           && surface.HostHwnd != IntPtr.Zero;

    /// <summary>这条通道的 mstscax 会话状态；没有会话时返回 null。</summary>
    public MstscaxSurfaceState? MstscaxState(string? channelId)
        => _channelMstscax.TryGetValue(channelId ?? string.Empty, out var surface) ? surface.State : null;

    internal string DescribeMstscaxConnection(string? channelId)
    {
        var surface = GetMstscaxSurface(channelId ?? string.Empty);
        return surface switch
        {
            { IsLoginComplete: true } => "已登录",
            { State: MstscaxSurfaceState.Connected } => "登录待确认",
            { State: MstscaxSurfaceState.Connecting } => "连接中…",
            { State: MstscaxSurfaceState.Hosting } => "待连接",
            { State: MstscaxSurfaceState.Disconnected } => "已断开",
            { State: MstscaxSurfaceState.Failed } => "连接失败",
            _ => "未连接",
        };
    }

    /// <summary>
    /// 某通道当前 TCP 会话中的代理是否在线。
    /// 与任务启动闸门使用同一信号，避免旧版 status.json 残留把已断开的代理显示为在线。
    /// </summary>
    public bool? IsChannelAgentOnline(string? channelId)
    {
        if (string.IsNullOrWhiteSpace(channelId))
        {
            return null;
        }

        var channel = Config.Rdp.Channels.FirstOrDefault(c =>
            string.Equals(c.Id, channelId, StringComparison.OrdinalIgnoreCase));
        return channel is null ? null : _agentSessions.IsOnline(channel);
    }


    /// <summary>
    /// 这条通道的 mstscax 画面是否由**用户**锁定（顶条锁图标的状态）。
    ///
    /// <para>刻意排除「布局强制锁」：缩略画面本来就不许操作，如果那也算锁定，
    /// 锁图标会在切主时自己亮/灭，用户根本分不清哪个是自己锁的。</para>
    /// </summary>
    /// <summary>这条通道的 mstscax 画面是否已锁定本机输入。</summary>
    public bool IsMstscaxInputLocked(string? channelId)
        => SurfaceChannelPreference(channelId)?.InputLocked == true
           || (_channelMstscax.TryGetValue(channelId ?? string.Empty, out var surface)
               && !surface.InputEnabled
               && !IsMstscaxLayoutLocked(channelId));

    /// <summary>
    /// 布局级强制锁（多画面的缩略画面 = 不允许操作 RDP）。
    ///
    /// <para><b>为什么不复用 <see cref="SetMstscaxInputLocked"/></b>：那个会把状态写回
    /// <c>RdpChannel.InputLocked</c> 并落盘，是「用户偏好」。缩略格的锁是布局临时决定的，
    /// 落盘后切回主画面仍然锁着、重启也还锁着，等于把用户的设置改坏了。</para>
    ///
    /// <para>这里只下发一次、只记内存：1Hz 重排每拍都会调进来，靠
    /// <c>_mstscaxLayoutLocked</c> 的前后值比较挡住重复下发（管道写是有成本的）。</para>
    /// </summary>
    public void SetMstscaxLayoutLocked(string? channelId, bool locked)
    {
        var key = channelId ?? string.Empty;
        if (key.Length == 0)
        {
            return;
        }

        var wasLocked = _mstscaxLayoutLocked.TryGetValue(key, out var flag) && flag;
        _mstscaxLayoutLocked[key] = locked;
        if (wasLocked == locked)
        {
            return;
        }

        ApplyMstscaxInputGate(key);
    }

    /// <summary>
    /// 按「用户手锁 或 布局强制锁」算出这一路该不该收输入，并下发。
    ///
    /// <para>所有改动输入闸门的地方都走这里，避免两处状态各说各话：
    /// 缩略格变主画面时不能无脑解锁（用户可能自己锁着），
    /// 主画面变缩略格时也不能只看布局（用户本来就锁着就还是锁着）。</para>
    ///
    /// <returns>下发后的实际锁定状态；<c>null</c> = 这一路还没有可用画面（或下发失败）。</returns>
    /// <param name="manualLocked">
    /// 本次要写入的「用户手锁」值。传 <c>null</c> 表示按配置里已有的值算
    /// （布局锁那边就是这样调的）；<see cref="SetMstscaxInputLocked"/> 传新值，
    /// 这样可以在**写盘之前**先算出结果，下发失败就不改用户设置。
    /// </param>
    private bool? ApplyMstscaxInputGate(string key, bool? manualLocked = null)
    {
        if (!_channelMstscax.TryGetValue(key, out var surface) || surface.HostHwnd == IntPtr.Zero)
        {
            // 宿主还没起来：意图已经记在 _mstscaxLayoutLocked / 通道配置里，
            // 连接时会由 StartMstscaxChannel 再调一次。
            return null;
        }

        var manual = manualLocked ?? SurfaceChannelPreference(key)?.InputLocked == true;
        var locked = !_mstscaxFullScreenInput.ContainsKey(key) && (manual || IsMstscaxLayoutLocked(key));
        return surface.SetInputEnabled(!locked, AppendLog) ? locked : null;
    }

    private readonly ConcurrentDictionary<string, byte> _mstscaxFullScreenInput =
        new(StringComparer.OrdinalIgnoreCase);

    internal bool SetMstscaxFullScreenInput(string channelId, bool enabled)
    {
        if (enabled) _mstscaxFullScreenInput.TryAdd(channelId, 0);
        else _mstscaxFullScreenInput.TryRemove(channelId, out _);

        if (ApplyMstscaxInputGate(channelId) is not null) return true;
        if (enabled) _mstscaxFullScreenInput.TryRemove(channelId, out _);
        return false;
    }

    /// <summary>按通道记的「布局强制锁」意图（缩略画面 = true）。纯内存，不落盘。</summary>
    private readonly ConcurrentDictionary<string, bool> _mstscaxLayoutLocked
        = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>某通道当前是否被布局强制锁住输入。</summary>
    public bool IsMstscaxLayoutLocked(string? channelId)
        => _mstscaxLayoutLocked.TryGetValue(channelId ?? string.Empty, out var locked) && locked;

    /// <summary>
    /// 清空所有布局强制锁（离开多画面页 / 切回其它布局时）。
    ///
    /// <para>必须整体清：字典按通道记，而页面只覆盖「当前这一页」的通道 ——
    /// 第 2 页的通道如果带着 true 离开，下次在单画面页里打开它就会点不动，
    /// 且界面上没有任何「已锁定」的提示，极难自查。</para>
    /// </summary>
    public void ClearMstscaxLayoutLocks()
    {
        if (_mstscaxLayoutLocked.Count == 0)
        {
            return;
        }

        var lockedKeys = _mstscaxLayoutLocked
            .Where(pair => pair.Value)
            .Select(pair => pair.Key)
            .ToArray();

        _mstscaxLayoutLocked.Clear();

        foreach (var key in lockedKeys)
        {
            ApplyMstscaxInputGate(key);
        }
    }

    /// <summary>
    /// 锁定 / 解锁这条通道的 mstscax 画面输入。
    /// 返回设置后的实际状态；<c>null</c> 表示这一路还没有可用画面（调用方负责提示）。
    ///
    /// <para>状态同时写回 <see cref="RdpChannel.InputLocked"/>，重连 / 重启后按它恢复 ——
    /// 与 FreeRDP 模式的那条语义保持一致。</para>
    /// </summary>
    public bool? SetMstscaxInputLocked(string? channelId, bool locked)
    {
        var key = channelId ?? string.Empty;
        if (!_channelMstscax.TryGetValue(key, out var surface) || surface.HostHwnd == IntPtr.Zero)
        {
            return null;
        }

        // 先下发、成功了再写盘。
        //
        // 反过来（先写盘再下发）在这里行不通：布局强制锁把缩略画面锁住时，
        // 用户在缩略格里点「解锁」→ 偏好被写成 false 落盘，但输入其实仍然锁着
        // （布局锁还在），下次连上就变成「设置说没锁、实际锁着」。
        // 这里传新值算结果，落盘只跟着成功的那一次走。
        var applied = ApplyMstscaxInputGate(key, locked);
        if (applied is null)
        {
            return null;
        }

        PersistSurfaceToggle(key, channel => channel.InputLocked = locked);

        // 日志按**实际结果**写，不按请求值：缩略画面里点「解锁」时手锁清掉了，
        // 但布局锁还在、输入仍然进不去；这时候回一句「已解锁」就是把用户骗了。
        AppendLog(applied.Value == locked
            ? (locked
                ? "已锁定画面输入：鼠标与键盘不再送进这一路（画面照常刷新，远端不受影响）。"
                : "已解锁画面输入：鼠标与键盘恢复。")
            : "手锁已解除，但这一格是缩略画面，输入仍被布局锁住。");

        SurfaceRefreshRequested?.Invoke();

        // 返回**实际生效**的状态，不是请求值：缩略画面里点「解锁」时手锁虽然清掉了，
        // 布局强制锁还在，输入仍然进不去 —— 按请求值返回会让调用方以为已经放行。
        return applied.Value;
    }

    /// <summary>
    /// 断开并彻底收掉这一路 mstscax：宿主与控件一起销毁，按钮回到「连接」。
    ///
    /// <para>与 <see cref="DisconnectMstscaxSurface"/> 的区别：那个只断链、留着宿主可以再连；
    /// 这个连宿主一起释放，专供界面上的「断开」按钮。</para>
    /// </summary>
    public void CloseMstscaxChannel(string? channelId)
        => TryCloseMstscaxChannel(channelId, null);

    private bool TryCloseMstscaxChannel(string? channelId, ConnectedSurfaceTarget? expected)
    {
        var key = channelId ?? string.Empty;
        IMstscaxSurface? surface;
        MstscaxCaptureSession? captured = null;
        lock (GetChannelMstscaxLock(key))
        {
            if (expected is not null &&
                (!_mstscaxTargets.TryGetValue(key, out var current) || current != expected ||
                    GetMstscaxSurface(key) is not { State: MstscaxSurfaceState.Connected } currentSurface ||
                    !ReferenceEquals(currentSurface, expected.Connection)))
                return false;
            if (!_channelMstscax.TryRemove(key, out surface))
            {
                return false;
            }
            _mstscaxTargets.TryRemove(key, out _);
            _surfaceFreezeCache.Forget(key);
            if (_channelCapture.TryGetValue(key, out var capture) && capture.IsForSurface(surface))
                captured = capture;
        }

        AppendLog($"[mstscax] 断开通道「{SurfaceDisplayName(key)}」的画面会话。");
        if (captured is not null) DisposeCaptureSession(key, captured);
        surface.CloseSession(AppendLog);
        RequestSurfaceRefresh();
        return true;
    }

    /// <summary>回收所有已断开或失效的 mstscax 宿主进程（切换离开 mstscax 模式时调用，不打断仍在线的通道）。</summary>
    public void CloseIdleMstscaxChannels()
    {
        foreach (var pair in _channelMstscax.ToArray())
        {
            var state = pair.Value.State;
            if (state is MstscaxSurfaceState.Idle or MstscaxSurfaceState.Disconnected or MstscaxSurfaceState.Failed)
            {
                CloseMstscaxChannel(pair.Key);
            }
        }
    }


    private bool StartChannelMstsc(RdpChannel channel, string host, out string message)
    {
        _channelMstsc.Remove(channel.Id);
        var connectStartedAt = DateTime.UtcNow.ToFileTimeUtc();
        var started = RdpSessionService.Connect(host, out message, out var client,
            channel.DesktopWidth, channel.DesktopHeight, channel.Id, channel.User);
        RegisterChannelMstsc(channel, host, client, connectStartedAt);
        return started;
    }

    private bool StartSettingsMstsc(string host, out string message, int width, int height)
    {
        var channel = ChannelFromSettings();
        _channelMstsc.Remove(channel.Id);
        var connectStartedAt = DateTime.UtcNow.ToFileTimeUtc();
        var started = RdpSessionService.Connect(host, out message, out var client,
            width, height, channel.Id, channel.User);
        RegisterChannelMstsc(channel, host, client, connectStartedAt);
        return started;
    }

    private bool RegisterChannelMstsc(RdpChannel channel, string host, MstscClientIdentity? client, long connectStartedAt = 0)
    {
        if (client is { } identity)
        {
            foreach (var id in _channelMstsc.Where(pair => pair.Value.Client == identity).Select(pair => pair.Key).ToArray())
                _channelMstsc.Remove(id);
            _channelMstsc[channel.Id] = (RdpTargets.Normalize(host), channel.User, identity, connectStartedAt);
            return true;
        }
        return false;
    }

    private bool RegisterChannelMstsc(RdpChannel channel, string host, uint sessionId)
    {
        var processIds = RdpSessionService.FindMstscProcessIdsForSession(sessionId, channel.Id);
        if (processIds.Count != 1)
        {
            if (processIds.Count > 1)
                FailureLog.Write("mstsc-window.session-process-ambiguous", correlation: channel.Id,
                    code: unchecked((int)sessionId), observations: processIds.Count, level: FailureLog.Level.Warning);
            return false;
        }
        try
        {
            using var process = Process.GetProcessById(processIds[0]);
            return RegisterChannelMstsc(channel, host, MstscClientIdentity.TryCapture(process, channel.Id));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            FailureLog.Write("mstsc-window.register-session-process", ex, channel.Id, processIds[0], FailureLog.Level.Warning);
            return false;
        }
    }

    internal MstscClientIdentity? GetChannelMstsc(RdpChannel channel)
    {
        if (_channelMstsc.TryGetValue(channel.Id, out var entry)
            && string.Equals(entry.Host, RdpTargets.Normalize(channel.Host), StringComparison.OrdinalIgnoreCase)
            && string.Equals(entry.User, channel.User, StringComparison.OrdinalIgnoreCase)
            && MstscWindowPreview.FindWindow(entry.Client, channel.Id) != 0)
        {
            return entry.Client;
        }

        if (RdpTargets.IsLocal(channel.Host) &&
            RdpSessionService.TryGetReusableSession(channel.User, out var session) && session is not null &&
            RdpSessionService.EnumerateSessions().Count(active =>
                active.IsActive && string.Equals(active.UserName, session.UserName, StringComparison.OrdinalIgnoreCase)) == 1)
        {
            RegisterChannelMstsc(channel, RdpTargets.Normalize(channel.Host), session.Id);
            if (_channelMstsc.TryGetValue(channel.Id, out var current)) return current.Client;
        }

        return null;
    }

    /// <summary>断开目标会话（任务与收尾设置不受影响）。</summary>
    public void DisconnectSurface()
    {
        // 内嵌模式：断开 = ycn_rdp_disconnect（目标会话保留，语义 = mstsc「断开连接」）
        if (IsEmbeddedMode)
        {
            if (!HasAnySurface)
            {
                _ = DialogHelper.ShowMessageAsync("提示", "当前没有内嵌连接。");
                return;
            }

            RdpStatusText = "正在断开内嵌连接…";

            // 逐条断开：先打上「主动断开」抑制位，免得自动重连又把连接接回来
            foreach (var key in _embeds.Where(kv => kv.Value.Client is not null).Select(kv => kv.Key).ToList())
            {
                GetOrCreateConnection(key).UserDisconnect = true;
                DisposeSurface(key);
            }

            RdpStatusText = "内嵌连接已断开（目标会话保留）";
            RefreshRdpReadiness();
            return;
        }

        if (UsesMstscaxMode)
        {
            foreach (var surface in _channelMstscax.Values) surface.Disconnect(AppendLog);
            RdpStatusText = "mstscax ActiveX 已断开";
            RefreshRdpReadiness();
            return;
        }

        if (!RdpTargets.IsLocal(RdpSettings.TargetHost))
        {
            _ = DialogHelper.ShowMessageAsync("提示",
                $"目标是远程主机 {RdpTargets.Normalize(RdpSettings.TargetHost)}，断开操作只能在目标机器上执行（或用任务结束后的「断开会话」收尾方式）。");
            return;
        }

        // FindSession 走 WTS 枚举、DisconnectSession 是 Win32 调用，
        // 同步跑会卡住「断开」按钮。丢线程池，结果搬回 UI 线程再写界面。
        _ = DisconnectTargetSessionAsync(RdpSettings.TargetUser);
    }

    private async Task DisconnectTargetSessionAsync(string user)
    {
        try
        {
            var (session, message) = await Task.Run<(RdpSessionInfo? Session, string Message)>(() =>
            {
                var found = RdpSessionService.FindSession(user);
                if (found is null) return (null, string.Empty);
                RdpSessionService.DisconnectSession(found.Id, out var m);
                return (found, m);
            });

            EnqueueUi(() =>
            {
                if (session is null)
                {
                    _ = DialogHelper.ShowMessageAsync("提示", "找不到目标账户的会话，可能尚未连接或已注销。");
                    return;
                }
                RdpStatusText = "已请求断开目标会话";
                AppendLog($"[远程桌面] {message}");
                RefreshRdpReadiness();
            }, operation: "publish-session-disconnect");
        }
        catch (Exception ex)
        {
            FailureLog.Write("rdp-session.disconnect-target", ex, level: FailureLog.Level.Warning, localOnly: true);
            AppendLog($"[远程桌面] 断开会话失败：{ex.Message}");
        }
    }

    /// <summary>重开一个远程桌面窗口，让新的分辨率档位生效。</summary>
    public void ResizeSurface()
    {
        var (width, height) = RdpResolutionSize();
        if (width <= 0 || height <= 0)
        {
            AppendLog("[远程桌面] 当前是自动分辨率，窗口尺寸由系统默认值决定。想固定尺寸请在下拉框里选一个档位。");
            return;
        }

        AppendLog($"[远程桌面] 分辨率档位为 {width} × {height}，下次点「连接目标账户」时生效。");
        AppendLog("[远程桌面] 远程桌面客户端不支持在已连接的窗口上动态改尺寸，需要断开后重新连接。");
    }

    /// <summary>取配置里的分辨率；0 × 0 表示交给系统默认。</summary>
    private (int Width, int Height) RdpResolutionSize()
    {
        var width = RdpResolutions.Normalize(
            RdpSettings.DesktopWidth, RdpResolutions.MinWidth, RdpResolutions.MaxWidth);
        var height = RdpResolutions.Normalize(
            RdpSettings.DesktopHeight, RdpResolutions.MinHeight, RdpResolutions.MaxHeight);
        return (width, height);
    }

    // ---- M5：内嵌连接通道（client_mode = embedded，计划书 §5.6）----
    //
    // M6 起改成「每通道一份」：一个 RdpEmbeddedClient 同一时刻只能挂一个渲染视图，
    // 所以"多路画面同时可见"（网格 / 弹出窗口）的前提是每条通道各有各的连接实例。
    // Key = 通道 id；空串 "" = 设置页那个不属于任何通道的入口。

    private readonly Dictionary<string, EmbedConnection> _embeds = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>最近建立 / 操作过的那条（供「当前画面归属」一类旧属性查询）。</summary>
    private string _embedActiveKey = string.Empty;

    /// <summary>
    /// 一条内嵌画面的全部运行时状态。
    /// 之所以要打包成类：M6 之前这些是 VM 上的一组单例字段，
    /// 多通道并行时会互相覆盖（重试计数、看门狗、主动断开标志都会串台）。
    /// </summary>
    private sealed class EmbedConnection
    {
        /// <summary>通道 id；空串 = 设置页入口。</summary>
        public required string Key { get; init; }

        public RdpEmbeddedClient? Client { get; set; }
        public Task Teardown { get; set; } = Task.CompletedTask;
        public int ConnectGeneration { get; set; }
        public long ConnectStartedAt { get; set; }

        // 上次连接用的参数 —— 自动重连必须按原样重来：
        // 换了账户会登错人，换了分辨率会让会话尺寸跳变。
        public string LastHost { get; set; } = string.Empty;
        public string User { get; set; } = string.Empty;
        public int Width { get; set; }
        public int Height { get; set; }

        public bool UserDisconnect { get; set; }     // 用户/流程主动断开（取消待落地建连）

        /// <summary>
        /// 收尾释放画面的延迟定时器。
        ///
        /// <para>**必须挂字段**：局部 <c>CreateTimer()</c> 会被 GC 回收，Tick 永远不来
        /// （静默失败，见 MEMORY 里 DispatcherQueueTimer 那条）。</para>
        /// </summary>
        public DispatcherQueueTimer? FinishTimer { get; set; }

        /// <summary>
        /// 这路画面上次结束的原因（"会话已注销" / "会话已断开"）。
        ///
        /// <para>为什么不能只靠 client 是否为 null：没有画面时格子的占位文案与角标
        /// 需要说清"为什么没有"，否则用户看到的就是一句干巴巴的"未连接"，
        /// 分不出是自己断的、还是收尾把会话注销了。重新连接时清空。</para>
        /// </summary>
        public string? EndReason { get; set; }

        /// <summary>
        /// 画面是否已被「弹出独立窗口」占用。
        /// 占用的通道，页面内格子只显示提示、不挂 client —— 两个渲染器挂同一 client 会打架。
        /// </summary>
        public bool PoppedOut { get; set; }

        /// <summary>
        /// 用户在这格画面上点了「锁定」：鼠标穿透 + 键盘映射都说停就停。
        ///
        /// 与「键盘焦点」不是一回事 —— 焦点只决定按键去处，锁定是彻底不再往远端送输入。
        /// 每通道独立（多画面时锁一格不影响别格），且**跨重连保留**：
        /// 自动重连后回到锁前状态，不会因为掉线重连把锁悄悄解开。
        /// 只放在运行时（EmbedConnection）里、不写 config.json —— 这是「防误触」的临时闸，
        /// 重启应用即复位为未锁。
        /// </summary>
        public bool InputLocked { get; set; }

        /// <summary>用户在这格画面上点了「静音」：本机不放远端声音（每通道独立，运行时不落盘）。</summary>
        public bool LocalMuted { get; set; }

        // 事件处理器引用（闭包捕获本对象）——解绑时必须用同一批委托实例
        public EventHandler<(int Session, uint Width, uint Height)>? OnConnected;
        public EventHandler<(int Session, int Reason, string Detail)>? OnDisconnected;
    }

    /// <summary>最近建立 / 操作的内嵌画面所属通道 id；当前无任何内嵌连接时为空串。</summary>
    public string ActiveEmbedChannelId => _embeds.Count == 0 ? string.Empty : _embedActiveKey;

    /// <summary>当前内嵌画面所属通道的名字（给提示文案与日志用）。</summary>
    public string ActiveEmbedChannelName => SurfaceDisplayName(_embedActiveKey);

    private string SurfaceDisplayName(string key)
    {
        if (key.Length == 0)
        {
            return "当前设置";
        }

        return _sessions.FirstOrDefault(s => s.IsRemote
            && string.Equals(s.ChannelId, key, StringComparison.OrdinalIgnoreCase))?.DisplayName ?? key;
    }

    /// <summary>取某条通道的内嵌连接实例（通道页画面挂载用）；无则 null。</summary>
    public RdpEmbeddedClient? GetSurfaceClient(string? channelId)
        => _embeds.TryGetValue(channelId ?? string.Empty, out var conn) ? conn.Client : null;

    /// <summary>这条通道当前有没有内嵌画面。</summary>
    public bool HasSurface(string? channelId) => GetSurfaceClient(channelId) is not null;

    /// <summary>当前有内嵌画面的全部通道 id（可能含设置页入口的空串）。</summary>
    public IReadOnlyList<string> SurfaceChannelIds =>
        _embeds.Where(kv => kv.Value.Client is not null).Select(kv => kv.Key).ToList();

    /// <summary>当前有没有任何内嵌画面。</summary>
    public bool HasAnySurface => _embeds.Values.Any(c => c.Client is not null);

    /// <summary>这条通道的画面是否已被「弹出独立窗口」占用。</summary>
    public bool IsSurfacePoppedOut(string? channelId)
        => _embeds.TryGetValue(channelId ?? string.Empty, out var conn) && conn.PoppedOut;

    /// <summary>
    /// 这路画面上次结束的原因（"会话已注销" / "会话已断开"）；空 = 没有记录。
    /// 用来在没有画面时给出「为什么没有」——占位文案与格子角标都读它。
    /// </summary>
    public string? SurfaceEndReason(string? channelId)
        => _embeds.TryGetValue(channelId ?? string.Empty, out var conn) ? conn.EndReason : null;

    /// <summary>
    /// 这条通道的内嵌画面是否处于「锁定」状态（鼠标穿透 + 键盘映射都说停就停）。
    /// 没有内嵌连接时恒为 false —— 没画面就没得锁。
    /// </summary>
    public bool IsSurfaceInputLocked(string? channelId)
        => (_embeds.TryGetValue(channelId ?? string.Empty, out var conn) && conn.InputLocked)
           || SurfaceChannelPreference(channelId)?.InputLocked == true;

    /// <summary>这条通道的内嵌画面是否被本机静音（远端仍在出声，只是本机不放）。</summary>
    public bool IsSurfaceMuted(string? channelId)
        => (_embeds.TryGetValue(channelId ?? string.Empty, out var conn) && conn.LocalMuted)
           || SurfaceChannelPreference(channelId)?.LocalMuted == true;

    /// <summary>
    /// 设置某条通道画面的「锁定」状态。返回设置后的实际状态；false 表示没有内嵌连接。
    /// 只改运行时标志 —— 锁定期间 RdpView 不转发指针/键盘，点解锁按钮仍然有效（它不走画面输入隧道）。
    /// </summary>
    public bool SetSurfaceInputLocked(string? channelId, bool locked)
    {
        var key = channelId ?? string.Empty;
        if (!_embeds.TryGetValue(key, out var conn) || conn.Client is null)
        {
            return false;
        }

        conn.InputLocked = locked;
        PersistSurfaceToggle(key, channel => channel.InputLocked = locked);
        AppendSurfaceLog(key, locked
            ? "已锁定画面输入：鼠标穿透与键盘映射都停用，点「已锁定」可解锁。"
            : "已解锁画面输入：鼠标与键盘恢复转发。");
        // 状态栏（1Hz 刷新）会跟着改，这里主动叫一次让 UI 立刻反应
        SurfaceRefreshRequested?.Invoke();
        return locked;
    }

    /// <summary>
    /// 设置某条通道画面的「静音」状态。返回设置后的实际状态；false 表示没有内嵌连接。
    /// </summary>
    public bool SetSurfaceMuted(string? channelId, bool muted)
    {
        var key = channelId ?? string.Empty;

        // mstscax 路径：按宿主进程静音。
        // 一通道一进程之后每路有独立的 WASAPI 会话，静这一路不会影响另一路 ——
        // 这正是当初选「一进程一路」的直接收益。
        if (_channelMstscax.TryGetValue(key, out var surface))
        {
            var applied = surface.SetLocalMuted(muted, AppendLog);
            PersistSurfaceToggle(key, channel => channel.LocalMuted = muted);
            AppendSurfaceLog(key, applied
                ? (muted
                    ? "已静音：这条通道的远端声音不在本机播放（远端照常出声）。"
                    : "已取消静音：恢复在本机播放这条通道的远端声音。")
                : "静音未生效：宿主进程可能还没建立音频会话，等画面连上后再点一次。");
            SurfaceRefreshRequested?.Invoke();
            return applied ? muted : !muted;
        }

        if (!_embeds.TryGetValue(key, out var conn) || conn.Client is null)
        {
            return false;
        }

        conn.LocalMuted = muted;
        PersistSurfaceToggle(key, channel => channel.LocalMuted = muted);
        // 原生侧按本会话静音（rdpsnd 音量置 0）：不用断线重连，立即生效
        var muteAccepted = conn.Client.SetMuted(muted);
        if (!muted && RdpSettings.AudioEnabled)
        {
            EnsureControllerAudioUnmutedIfNeeded(key);
        }
        AppendSurfaceLog(key, !muteAccepted ? "本次静音设置未能应用，已保留请求。请查看本通道的运行诊断。"
            : muted ? "已静音：这条通道的远端声音不在本机播放（远端照常出声）。"
            : "已取消静音：恢复在本机播放这条通道的远端声音。");
        SurfaceRefreshRequested?.Invoke();
        return muted;
    }

    /// <summary>
    /// 清除此前 mstscax 宿主进程（同为 Yomori.exe）可能遗留在 Windows 音量合成器里的进程级静音位。
    /// FreeRDP / direct_gpu 的单路静音由原生 rdpsnd 按会话丢弃 PCM 实现，主控自身音频会话应保持开启。
    /// </summary>
    private void EnsureControllerAudioUnmutedIfNeeded(string key)
    {
        if (ProcessAudioMute.ClearOwnMuteIfMuted(out var wasMuted, out var err, key))
        {
            if (wasMuted)
            {
                AppendSurfaceLog(key, "检测到 Windows 音量合成器存在主控进程静音残留（常见于曾静音过 mstscax 宿主），已自动恢复主控音频输出。");
            }
        }
        else if (!string.IsNullOrWhiteSpace(err))
        {
            AppendSurfaceLog(key, $"检查主控音频会话静音状态失败：{err}");
        }
    }

    /// <summary>按通道 id 找运行时快照或配置里的通道（找不到返回 null）。</summary>
    private RdpChannel? SurfaceChannelPreference(string? channelId)
    {
        var key = channelId ?? string.Empty;
        return _sessions.FirstOrDefault(s => s.IsRemote
                && string.Equals(s.ChannelId, key, StringComparison.OrdinalIgnoreCase))?.Channel
            ?? Config.Rdp.Channels.FirstOrDefault(c =>
                string.Equals(c.Id, key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 把当前这套运行期配置写回对应通道并立刻落盘。
    /// 只改动目标通道本身，不走 <see cref="SaveConfig"/> 那条全量入口 —— 那条会重排 order、
    /// 重新同步开机自启项，静音/锁定这种小开关不该有这种副作用。
    /// </summary>
    private void PersistSurfaceToggle(string key, Action<RdpChannel> apply)
    {
        // 空 id = 设置页那个不属于任何通道的入口，没有可持久化的归属；
        // 它仍然在当前会话内即时生效，但不应该借道写到任意默认通道上。
        if (key.Length == 0)
        {
            return;
        }

        var channel = SurfaceChannelPreference(key);
        if (channel is null)
        {
            return;
        }

        apply(channel);

        try
        {
            _configManager.Save(Config);
        }
        catch (Exception ex)
        {
            FailureLog.Write("rdp-surface.save-toggle", ex, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            // 开关本身已经生效，不让落盘失败回滚用户刚做的选择；只把问题写进运行日志。
            AppendSurfaceLog(key, $"保存画面开关失败：{ex.Message}");
        }
    }

    /// <summary>标记 / 撤销「画面已弹出到独立窗口」。</summary>
    public void MarkSurfacePoppedOut(string? channelId, bool poppedOut)
    {
        var key = channelId ?? string.Empty;
        if (_embeds.TryGetValue(key, out var conn))
        {
            conn.PoppedOut = poppedOut;
        }
    }

    /// <summary>返回该通道上次连接用的分辨率（弹出窗口新建画面时沿用，避免画面变形）。</summary>
    public (int Width, int Height) SurfaceLastSize(string? channelId)
    {
        var key = channelId ?? string.Empty;
        return _embeds.TryGetValue(key, out var conn) ? (conn.Width, conn.Height) : (0, 0);
    }

    /// <summary>
    /// 多画面网格要展示的通道 id。顺序稳定（配置顺序在前），避免 1Hz 刷新时格位跳来跳去：
    /// <list type="number">
    /// <item>配置里**启用中**的通道 —— 不跑任务也能进网格，格子里给「连接到这条通道」；</item>
    /// <item>本轮在跑的通道（含配置里已删 / 已停用的 —— 在跑就必须看得见）；</item>
    /// <item>还剩有活画面的通道（设置页入口的空串不进网格）。</item>
    /// </list>
    /// </summary>
    public IReadOnlyList<string> SurfaceGridChannelIds
    {
        get
        {
            var ids = new List<string>();

            void AddIfNew(string? id)
            {
                if (!string.IsNullOrWhiteSpace(id)
                    && !ids.Contains(id, StringComparer.OrdinalIgnoreCase))
                {
                    ids.Add(id);
                }
            }

            foreach (var channel in Config.Rdp.Channels.Where(c => c.Enabled))
            {
                AddIfNew(channel.Id);
            }

            foreach (var s in _sessions.Where(s => s.IsRemote))
            {
                AddIfNew(s.ChannelId);
            }

            foreach (var key in SurfaceChannelIds)
            {
                AddIfNew(key);
            }

            IEnumerable<string> nativeKeys = UsesMstscaxMode ? _mstscaxTargets.Keys : _channelMstsc.Keys;
            foreach (var key in nativeKeys)
            {
                if (GetConnectedSurfaceTarget(key) is not null) AddIfNew(key);
            }

            return ids;
        }
    }

    /// <summary>通道 id → 显示名（网格标题 / 弹窗标题用）。</summary>
    public string ChannelDisplayName(string? channelId)
    {
        var key = channelId ?? string.Empty;
        if (key.Length == 0)
        {
            return "当前设置";
        }

        return Config.Rdp.Channels
            .FirstOrDefault(c => string.Equals(c.Id, key, StringComparison.OrdinalIgnoreCase))?.DisplayName
            ?? key;
    }

    /// <summary>该通道画面当前的状态摘要（网格角标用）。</summary>
    public string SurfaceStateText(string? channelId)
    {
        var key = channelId ?? string.Empty;

        if (GetSurfaceClient(key) is null)
        {
            // 收尾把会话注销 / 断开之后，这里要说清"为什么没有画面"，
            // 否则和"从来没连过"长得一模一样（用户实测分不出来，2026-11-03）。
            return SurfaceEndReason(key) is { Length: > 0 } ended ? ended : "未连接";
        }

        if (IsSurfacePoppedOut(key))
        {
            return "已在独立窗口显示";
        }

        var session = _sessions.FirstOrDefault(s => s.IsRemote
            && string.Equals(s.ChannelId, key, StringComparison.OrdinalIgnoreCase));

        if (session is null)
        {
            return "已连接";
        }

        return session.IsActive
            ? (string.IsNullOrEmpty(session.CurrentTask) ? "执行中" : $"执行中 · {session.CurrentTask}")
            : session.StatusText;
    }

    /// <summary>连接方式下拉框数据源。</summary>
    public IReadOnlyList<KeyValuePair<string, string>> ClientModeItems => ClientModes.Items;

    /// <summary>内嵌画面解码方式选项（绑到设置页的下拉框）。</summary>
    public IReadOnlyList<KeyValuePair<string, string>> DecodeBackendItems => DecodeBackends.Items;

    /// <summary>内嵌画面渲染后端选项（绑到设置页的下拉框）。</summary>
    public IReadOnlyList<KeyValuePair<string, string>> RenderBackendItems => RenderBackends.Items;

    /// <summary>当前是否为 RdpView 内嵌表面模式（FreeRDP 内嵌 或 显存直传）。</summary>
    public bool IsEmbeddedMode => ClientModes.UsesEmbeddedSurface(RdpSettings.ClientMode);

    /// <summary>当前是否为显存直传模式（client_mode = direct_gpu）。</summary>
    public bool IsDirectGpuMode => ClientModes.IsDirectGpu(RdpSettings.ClientMode);

    /// <summary>原生子窗口形态的 mstscax（控件直接接收键鼠，宿主是主控的子窗口）。</summary>
    public bool IsMstscaxMode => ClientModes.Normalize(RdpSettings.ClientMode) == ClientModes.Mstscax;

    /// <summary>
    /// 纹理形态的 mstscax：宿主窗口 DWM 隐身、主控用 WGC 取纹理画进 WinUI。
    ///
    /// <para>它与 <see cref="IsMstscaxMode"/> 共用连接/宿主/凭据/锁定这一整套生命周期，
    /// 差别只在「呈现与输入投递」；因此**路由判断一律用 <see cref="UsesMstscaxMode"/>**，
    /// 只有涉及原生 HWND 定位、reparent、全屏 overlay 的地方才区分这两个属性。</para>
    /// </summary>
    public bool IsMstscaxCaptureMode => ClientModes.Normalize(RdpSettings.ClientMode) == ClientModes.MstscaxCapture;

    /// <summary>是否使用 ActiveX 控件（原生嵌入 或 纹理），决定连接路由与宿主生命周期。</summary>
    public bool UsesMstscaxMode => IsMstscaxMode || IsMstscaxCaptureMode;

    /// <summary>
    /// 画面静态帧缓存：通道 + 连接实例 + 控件窗口 → （清晰, 模糊）。
    ///
    /// <para>放在 VM 而不是页面里，是为了**跨页面导航保留**：页面切换会重建视觉树，
    /// 页面字段里的 ImageSource 跟着没了；存在这里才能让「离开时留一张模糊图、
    /// 回来时从模糊渐变到清晰」成立。</para>
    /// </summary>
    private readonly SurfaceFreezeCache _surfaceFreezeCache = new();

    private SurfaceFreezeCache.Identity? CurrentFreezeIdentity(string channelId)
    {
        if (!IsMstscaxMode || GetConnectedSurfaceTarget(channelId) is not { } target ||
            target.Connection is not IMstscaxSurface surface)
            return null;
        var hwnd = surface.ControlHwnd;
        return hwnd == IntPtr.Zero ? null : new(surface, target.ConnectStartedAt, hwnd);
    }

    internal SurfaceFreezeCache.Capture? BeginSurfaceFreezeCapture(string channelId)
        => _surfaceFreezeCache.Begin(channelId, CurrentFreezeIdentity);

    internal bool TryPublishSurfaceFreeze(SurfaceFreezeCache.Capture capture,
        Microsoft.UI.Xaml.Media.ImageSource sharp, Microsoft.UI.Xaml.Media.ImageSource blurred)
        => _surfaceFreezeCache.Publish(capture, sharp, blurred, CurrentFreezeIdentity);

    internal bool IsCurrentSurfaceFreeze(string channelId, SurfaceFreezeCache.Frame frame)
        => string.Equals(channelId, frame.Captured.ChannelId, StringComparison.OrdinalIgnoreCase) &&
            SurfaceFreezeCache.SameSource(frame.Captured.Source, CurrentFreezeIdentity(channelId));

    internal bool TryReadSurfaceFreeze(string channelId, out SurfaceFreezeCache.Frame frame)
        => _surfaceFreezeCache.TryRead(channelId, CurrentFreezeIdentity, out frame);

    /// <summary>最近建立 / 操作的那条内嵌连接实例（null = 当前无任何内嵌画面）。</summary>
    public RdpEmbeddedClient? ActiveEmbedClient => GetSurfaceClient(_embedActiveKey);

    /// <summary>
    /// 内嵌连接集合发生变化（发起连接 / 释放）。可能在任意线程触发，订阅方自行调度到 UI 线程。
    /// </summary>
    public event Action? EmbedClientChanged;

    /// <summary>
    /// 请求画面格子刷新顶部条（锁定 / 静音这类开关变了）。
    /// 与 <see cref="EmbedClientChanged"/> 分开：那个是"某一格有连接 / 没连接"的结构性变化，
    /// 页面要重建网格；这个只是"开关状态变了"，格子重画一遍就行。
    /// </summary>
    public event Action? SurfaceRefreshRequested;

    /// <summary>
    /// 发起内嵌连接。同步发起、异步回调；凭据取自 Windows 凭据管理器。
    /// <para>黑屏自愈（M5 实测）：重连**同分辨率**会话时服务器不重绘桌面（RestoreRect 被无视），
    /// 画面永远黑屏。对策：请求宽按重试次数 +2（保持偶数不被服务器取整），必然与会话当前
    /// 分辨率不同 → 强制 resize → 服务器全量重绘；连接 6 秒后画面仍黑则宽再 +2 重连（最多 3 次）。</para>
    /// </summary>
    /// <param name="channelId">通道 id（空串 = 设置页入口）——M6 起连接按通道分家。</param>
    /// <param name="host">目标主机。</param>
    /// <param name="targetUser">目标账户（多通道下每条通道各用各的账户与凭据）。</param>
    /// <param name="width">期望宽度，0 = 用默认。</param>
    /// <param name="height">期望高度，0 = 用默认。</param>
    private bool TryStartEmbeddedConnect(
        string channelId, string host, string? targetUser, int width, int height, out string message, Func<bool>? stillCurrent = null)
    {
        message = string.Empty;
        var key = channelId ?? string.Empty;
        var normalized = RdpTargets.Normalize(host);

        // 按「主机 + 账户」取凭据（走 ResolvePassword 兼容 127.0.0.1 升级到 127.0.0.2 的历史凭据键）
        var password = RdpSessionService.ResolvePassword(normalized, targetUser);
        if (password is null)
        {
            message = "该主机还没有保存凭据，请先在「会话通道」页点「保存凭据」。";
            return false;
        }

        // 账户名允许 "DOMAIN\user" 写法
        var user = (targetUser ?? string.Empty).Trim();
        string? domain = null;
        var backslash = user.IndexOf('\\');
        if (backslash > 0)
        {
            domain = user[..backslash];
            user = user[(backslash + 1)..];
        }

        DisposeSurface(key, endReason: null); // 幂等清理本通道的旧实例（不重置黑屏重试计数）

        var conn = GetOrCreateConnection(key);
        var generation = ++conn.ConnectGeneration;
        // 重新建连：上次的"已注销 / 已断开"作废，并取消还没落地的收尾释放，
        // 否则它会在新连接起来之后把画面又拆一遍。
        conn.EndReason = null;
        StopFinishTimer(conn);

        if (!conn.Teardown.IsCompleted)
        {
            conn.UserDisconnect = false;
            var teardown = conn.Teardown;
            _ = ContinueConnectAfterTeardownAsync();
            message = "等待旧内嵌连接释放后重新连接…";
            return true;

            async Task ContinueConnectAfterTeardownAsync()
            {
                try { await teardown.ConfigureAwait(false); }
                catch (Exception ex)
                {
                    FailureLog.Write("rdp-surface.await-teardown", ex,
                        level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                    AppendSurfaceLog(key, "旧连接释放失败：" + ex.Message);
                    return;
                }
                Post(() =>
                {
                    if (generation == conn.ConnectGeneration && !conn.UserDisconnect && conn.Client is null &&
                        (stillCurrent is null || stillCurrent()))
                    {
                        TryStartEmbeddedConnect(key, host, targetUser, width, height, out _, stillCurrent);
                    }
                });
            }
        }
        conn.LastHost = normalized;
        conn.User = (targetUser ?? string.Empty).Trim();
        conn.ConnectStartedAt = DateTime.UtcNow.ToFileTimeUtc();
        conn.Width = width;
        conn.Height = height;
        conn.UserDisconnect = false; // 主动连接：解除自动重连抑制
        // 连接实例会换新，但用户选择的静音 / 锁定属于这一条通道：
        // 从持久配置回填运行态，确保手动重连与掉线自动重连都会恢复上次选择。
        if (SurfaceChannelPreference(key) is { } preference)
        {
            conn.LocalMuted = preference.LocalMuted;
            conn.InputLocked = preference.InputLocked;
        }

        // 事件处理器闭包捕获 conn 本身 —— 多通道并存时才知道回调属于哪条通道。
        // 引用存在 conn 上，释放时用同一批委托实例解绑。
        var connectAt = Stopwatch.GetTimestamp();
        var client = new RdpEmbeddedClient { DiagnosticChannelId = key };
        var useDirectGpu = RdpTargets.IsLocal(normalized)
            && (IsDirectGpuMode || Array.Exists(Environment.GetCommandLineArgs(), a =>
                string.Equals(a, "--enable-direct-gpu", StringComparison.OrdinalIgnoreCase)));
        if (useDirectGpu)
        {
            var targetChannel = Channels.FirstOrDefault(c => string.Equals(c.Id, key, StringComparison.OrdinalIgnoreCase))
                ?? (string.Equals(key, SettingsChannelId, StringComparison.OrdinalIgnoreCase) ? ChannelFromSettings() : null);
            // 显存直传依赖副会话代理连入主控 TCP 端口；若启动时该通道尚未建监听（新建通道 / 晚保存密码），
            // 在建立显存直传时立即拉起监听，避免代理持续 10061 与主控无限干等。
            if (targetChannel is not null)
            {
                _agentSessions.GetOrCreate(targetChannel, waitForClose: !_dispatcher.HasThreadAccess);
            }
            Func<DirectGpuAgentWakeResult>? wakeAgent = targetChannel is not null && RdpTargets.IsLocal(targetChannel.Host)
                ? () =>
                {
                    var taskName = AgentAutoStartTask.TaskName(targetChannel.User, targetChannel.Id);
                    if (AgentAutoStartTask.TryRun(targetChannel.User, targetChannel.Id, out var wakeError))
                    {
                        return new DirectGpuAgentWakeResult(true, false, taskName, null);
                    }
                    // 同时结合本地化文案与 schtasks /query 退出码，确保非中英文 Windows 系统也能准确识别任务缺失。
                    var taskMissing = AgentAutoStartTask.IsMissingTaskError(wakeError)
                        || !AgentAutoStartTask.TryQuery(targetChannel.User, targetChannel.Id);
                    return new DirectGpuAgentWakeResult(false, taskMissing, taskName, wakeError);
                }
                : null;
            var slug = string.IsNullOrWhiteSpace(key) ? user : key;
            var gpuBridge = new DirectGpuBridge(
                slug,
                targetUser ?? user,
                (uint)Math.Max(width, 640),
                (uint)Math.Max(height, 480),
                client,
                () => targetChannel is null ? null : _agentSessions.TryGetServer(targetChannel),
                msg => AppendSurfaceLog(key, msg),
                wakeAgent: wakeAgent);
            gpuBridge.SetTaskQueueActive(IsRunning);
            client.DirectBridge = gpuBridge;
        }
        client.SurfaceLifecycle = attached => WriteRdpTrace(key, attached ? "rdp_attach" : "rdp_detach", 0, 0);
        client.ErrorOccurred += (_, e) => WriteRdpTrace(key, "rdp_failed", e.Code, (long)Stopwatch.GetElapsedTime(connectAt).TotalMilliseconds);
        WriteRdpTrace(key, "rdp_connect", 0, 0);
        conn.OnConnected = (_, e) =>
        {
            WriteRdpTrace(key, "rdp_connected", 0, (long)Stopwatch.GetElapsedTime(connectAt).TotalMilliseconds);
            OnEmbedConnected(conn, client, e);
        };
        conn.OnDisconnected = (_, e) =>
        {
            WriteRdpTrace(key, "rdp_closed", e.Reason, (long)Stopwatch.GetElapsedTime(connectAt).TotalMilliseconds);
            Post(() => { if (ReferenceEquals(conn.Client, client)) OnEmbedDisconnected(conn, e); });
        };
        client.Connected += conn.OnConnected;
        client.Disconnected += conn.OnDisconnected;
        conn.Client = client;
        _embedActiveKey = key;
        // 静音状态在这里就下发（早于 Connect）：原生会话尚未建立，这次调用只会被记成
        // 「意图」并由 RdpEmbeddedClient 在 Connected 时补发 —— 别指望它当场生效。
        // 这样做的好处是 rdpsnd 起 DVC 之前标志就已经到位，不会在连上的一瞬间漏出一帧声音。
        if (conn.LocalMuted)
        {
            client.SetMuted(true);
        }
        else if (RdpSettings.AudioEnabled)
        {
            EnsureControllerAudioUnmutedIfNeeded(key);
        }
        EmbedClientChanged?.Invoke();

        var (address, port) = RdpSessionService.SplitHostPort(normalized);
        bool started;
        try
        {
            started = client.Connect(new RdpConnectInfo
            {
                Host = address,
                Port = (ushort)(port > 0 ? port : 3389),
                Username = user,
                Domain = domain,
                Password = password,
                DesktopWidth = (uint)(width > 0 ? width : 1280),
                DesktopHeight = (uint)(height > 0 ? height : 720),
                AllowSelfsigned = true,
                EnableAudio = RdpSettings.AudioEnabled,
                UseGfx = useDirectGpu ? true : RdpSettings.GfxEnabled,
                DirectGpuGfx = useDirectGpu,
                LowChromaAvc444 = useDirectGpu ? false : RdpSettings.LowChromaAvc444,
                DecodeBackend = RdpSettings.DecodeBackend,
                RenderBackend = RdpSettings.RenderBackend,
            });
        }
        catch (Exception ex)
        {
            FailureLog.Write("rdp-surface.begin-connect", ex, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            var errDetail = $"连接发起失败：{ex.Message}";
            AppendSurfaceLog(key, errDetail);
            Post(() => RdpStatusText = errDetail);
            DisposeSurface(key, errDetail);
            message = $"内嵌{errDetail}";
            return false;
        }
        if (!started)
        {
            AppendSurfaceLog(key, "连接发起失败（详见上方错误）。");
            DisposeSurface(key, "连接发起失败");
            message = "内嵌连接发起失败，详见运行日志。";
            return false;
        }

        var modeTag = useDirectGpu ? "direct_gpu（纯显存直传，无静默回退）" : "embedded";
        AppendSurfaceLog(key, $"正在连接 {normalized}（client_mode={modeTag}，音频={(RdpSettings.AudioEnabled ? "开" : "关")}）…");
        return true;
    }

    /// <summary>内嵌画面的日志：通道内嵌带通道前缀，设置页入口则只有 [内嵌]。</summary>
    private void WriteRdpTrace(string key, string stage, int value, long elapsed)
    {
        if (key.Length == 0) key = "00000000"; // settings-page preview, not a configured channel
        if (key.Length != 8 || !key.All(Uri.IsHexDigit)) return;
        _logger.WriteLine(FormattableString.Invariant($"[{DateTimeOffset.UtcNow:O}] [diag-v1] {stage} {key} 0 {value} {elapsed} {Environment.ProcessId}"));
    }

    private void AppendSurfaceLog(string key, string message)
    {
        var session = _sessions.FirstOrDefault(s => s.IsRemote
            && string.Equals(s.ChannelId, key, StringComparison.OrdinalIgnoreCase));

        if (session is not null)
        {
            AppendChannelLog(session, $"[内嵌] {message}");
        }
        else if (key.Length > 0)
        {
            AppendLog($"[通道：{ChannelDisplayName(key)}] [内嵌] {message}");
        }
        else
        {
            AppendLog($"[内嵌] {message}");
        }
    }

    /// <summary>取（或新建）某条通道的内嵌连接记录。字典条目刻意不随断开删除 —— 重试计数要跨连接保持。</summary>
    private EmbedConnection GetOrCreateConnection(string key)
    {
        if (_embeds.TryGetValue(key, out var existing))
        {
            return existing;
        }

        var created = new EmbedConnection { Key = key };
        _embeds[key] = created;
        return created;
    }

    private void OnEmbedConnected(EmbedConnection conn, RdpEmbeddedClient client, (int Session, uint Width, uint Height) e)
    {
        // 手动、任务自动和 MCP 连接共用真实成功事件。调度器在 UI 线程复核实例仍有效。
        _workingSetTrimScheduler.NotifyConnected("内嵌已连接", () => ReferenceEquals(conn.Client, client));

        // 原生事件循环线程回调：AppendLog 自带编组；UI 属性必须 Post 到 UI 线程
        // （直接设 RdpStatusText 会触发 x:Bind 跨线程 set_Text → RPC_E_WRONG_THREAD 崩溃）
        AppendSurfaceLog(conn.Key, $"连接建立：桌面 {e.Width}×{e.Height}，画面已嵌入窗口。");

        // 手动连接走这里：只有真正连上了才请求切回。
        // 任务批次期间不在这里动手 —— RunChannelsAsync 会在所有通道收敛后统一切一次。
        if (Volatile.Read(ref _channelRunDepth) == 0)
        {
            _ = TriggerControllerSessionReturnAsync("手动连接", true);
        }

        Post(() =>
        {
            if (RdpStatusText.Contains("内嵌连接中", StringComparison.Ordinal))
            {
                RdpStatusText = "内嵌画面已连接";
            }
        });
    }

    private void OnEmbedDisconnected(EmbedConnection conn, (int Session, int Reason, string Detail) e)
    {
        // 断开即直接把精确原因暴露到状态栏、画面占位与日志，不再后台静默重连。
        var detailText = string.IsNullOrWhiteSpace(e.Detail)
            ? $"连接已断开（reason={e.Reason}）"
            : $"连接断开：{e.Detail}";
        AppendSurfaceLog(conn.Key, $"{detailText}（目标会话保留；未自动后台重连）。");
        Post(() => RdpStatusText = detailText);
        DisposeSurface(conn.Key, detailText);
    }

    /// <summary>
    /// 释放某条通道的内嵌连接实例（ycn_rdp_disconnect：目标会话保留）。幂等，可在任意线程调用。
    ///
    /// 🔑 原生断开是<b>异步</b>做的（2026-10-12 改）：<c>ycn_rdp_disconnect</c> 会 join
    /// 原生 RDP 线程，最坏情况在 UI 线程上阻塞 5 秒。这里先在本方法内完成解绑与状态复位
    /// （立刻生效、界面马上松开），再把 <c>Dispose</c> 丢到工作线程去等。
    /// 注意：不重置黑屏重试计数——自动重连链路依赖它跨连接保持。
    /// 另外：字典条目刻意保留（重试计数与「已弹出窗口」标记要跨连接存活）。
    /// </summary>
    /// <param name="endReason">
    /// 这路画面为什么结束（写进 <see cref="EmbedConnection.EndReason"/>，供占位文案与角标显示）。
    /// 传 null = 不改（建连前的清理走这条，免得旧文案拦住新连接）。
    /// </param>
    public void DisposeSurface(string? channelId, string? endReason = "会话已断开")
    {
        var key = channelId ?? string.Empty;
        if (!_embeds.TryGetValue(key, out var conn) || conn.Client is null)
        {
            return;
        }

        var client = conn.Client;
        conn.Client = null;
        conn.PoppedOut = false;
        StopFinishTimer(conn);
        if (!string.IsNullOrEmpty(endReason))
        {
            conn.EndReason = endReason;
        }

        if (conn.OnConnected is not null)
        {
            client.Connected -= conn.OnConnected;
        }

        if (conn.OnDisconnected is not null)
        {
            client.Disconnected -= conn.OnDisconnected;
        }

        // ycn_rdp_disconnect 内部会 join 原生 RDP 线程（WaitForSingleObject 5 秒超时），
        // 在 UI 线程上等就是最长 5 秒的界面冻结 —— 点「断开」时用户会以为又卡死了。
        // 所以这里只做解绑，把真正的原生断开丢到工作线程；UI 侧立刻返回。
        // ⚠️ 不能改 client 内部的字段：解绑之后它只被这一个后台任务引用。
        conn.Teardown = Task.Run(async () =>
        {
            client.Dispose();
            // A five-second native wait timeout is not permission to start another session.
            await client.Completion.ConfigureAwait(false);
        });

        if (string.Equals(_embedActiveKey, key, StringComparison.OrdinalIgnoreCase) && !HasAnySurface)
        {
            _embedActiveKey = string.Empty;
        }

        AppendSurfaceLog(key, string.Equals(endReason, "会话已注销", StringComparison.Ordinal)
            ? "内嵌连接已释放（会话已注销，画面结束）。"
            : "内嵌连接已断开（目标会话保留中）。");
        EmbedClientChanged?.Invoke();
    }

    /// <summary>
    /// 收尾方式把会话交给系统处置（注销 / 断开）时，主动收回这路画面。
    ///
    /// <para>**为什么不能等原生的断开回调**（2026-11-03 实测）：会话一注销，RDP 传输就断了，
    /// 但原生 teardown 可能卡在 <c>freerdp_disconnect</c> 之后的释放里，终态回调永远不来 ——
    /// 于是画面定格在"正在注销"那一帧、状态停在任务文案、切页回来还是一片灰。
    /// 这里按"我们自己已经知道的事实"（收尾方式）先收口，不等原生。</para>
    ///
    /// <para>延迟一拍（1.5 秒）是让代理先把注销 / 断开真正发出去：我们断的是本端画面，
    /// 不影响目标会话的处置，但抢在收尾动作之前断开，日志顺序会变成"画面先没了、会话还在"。</para>
    /// </summary>
    private void ScheduleSurfaceReleaseAfterFinish(RdpChannelSession session, string finishMode, string correlation)
    {
        if (!session.IsRemote)
        {
            return;
        }

        var mode = SessionFinishModes.Normalize(finishMode);
        if (mode == SessionFinishModes.Keep)
        {
            return;
        }

        var key = session.ChannelId;
        if (!HasSurface(key))
        {
            return;
        }

        var endReason = mode == SessionFinishModes.Logoff ? "会话已注销" : "会话已断开";

        Post(() =>
        {
            if (!_embeds.TryGetValue(key, out var conn) || conn.Client is null)
            {
                return;
            }

            var client = conn.Client;
            StopFinishTimer(conn);
            var timer = _dispatcher.CreateTimer();
            conn.FinishTimer = timer;   // 必须挂住：局部 timer 会被 GC，Tick 永不来（静默失败）
            timer.Interval = TimeSpan.FromSeconds(1.5);
            timer.IsRepeating = false;
            timer.Tick += (_, _) =>
            {
                if (!ReferenceEquals(conn.FinishTimer, timer)) return;
                conn.FinishTimer = null;
                if (!_embeds.TryGetValue(key, out var current) || !ReferenceEquals(current, conn) ||
                    !ReferenceEquals(conn.Client, client) || _sessions.Any(candidate =>
                        string.Equals(candidate.ChannelId, key, StringComparison.OrdinalIgnoreCase) && _runBatch.IsPending(candidate))) return;

                RunCompletionStep("dispatch.log-finished-surface-release", correlation, () =>
                    AppendSurfaceLog(key, $"任务已收尾（{SessionFinishModes.Label(mode)}），释放画面：{endReason}。"));
                RunCompletionStep("dispatch.dispose-finished-surface", correlation, () => DisposeSurface(key, endReason));
            };
            timer.Start();
        }, correlation);
    }

    /// <summary>停掉还没落地的收尾释放（重新建连 / 重复收尾时用）。</summary>
    private static void StopFinishTimer(EmbedConnection conn)
    {
        var timer = conn.FinishTimer;
        conn.FinishTimer = null;
        timer?.Stop();
    }

    /// <summary>断开全部内嵌画面（窗口关闭 / 退出应用时用）。</summary>
    public void DisposeEmbedClient()
    {
        foreach (var key in _embeds.Keys.ToList())
        {
            var connection = _embeds[key];
            connection.UserDisconnect = true;
            connection.ConnectGeneration++;
            DisposeSurface(key);
        }
    }

    /// <summary>当前展示通道的事件列表（跟着 <see cref="ActiveSession"/> 走）。</summary>
    public ObservableCollection<RdpTaskEvent> RdpEvents => _activeSession?.Events ?? _emptyEvents;

    /// <summary>当前展示通道的独立实时外部日志列表。</summary>
    public ObservableCollection<RdpLiveLog> RdpExternalLogs => _activeSession?.ExternalLogs ?? _emptyExternalLogs;

    /// <summary>本轮执行涉及的全部通道会话（「本地执行」组在最前）。</summary>
    public IReadOnlyList<RdpChannelSession> Sessions => _sessions;

    /// <summary>
    /// 当前展示的通道。M4 引入通道页面后由页面切换来设置；在此之前取第一条远程通道
    /// （没有就取本地组），保持"单通道观感"与改造前完全一致。
    /// </summary>
    public RdpChannelSession? ActiveSession
    {
        get => _activeSession;
        set
        {
            if (ReferenceEquals(_activeSession, value))
            {
                return;
            }

            _activeSession = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(RdpEvents));
            OnPropertyChanged(nameof(RdpExternalLogs));
            OnPropertyChanged(nameof(ActiveChannelName));
            MirrorActiveSession();
        }
    }

    /// <summary>页头 / 菜单上显示的通道名。</summary>
    public string ActiveChannelName => _activeSession?.DisplayName ?? "未连接";

    /// <summary>本轮是否存在远程通道（决定进度区是否有意义）。</summary>
    public bool HasRemoteSession => _sessions.Any(s => s.IsRemote);

    /// <summary>
    /// 把活跃通道的状态镜像到界面属性上。
    ///
    /// <c>RdpPhase</c> / <c>RdpProgress</c> / <c>RdpHeartbeatText</c> 这些原本就是 VM 自己的
    /// 字段、被 XAML 直接绑定；镜像之后 XAML 一行都不用改，单通道观感与改造前一致。
    /// M4 拆出各通道页面时再改成直接绑 Session。
    /// </summary>
    private void MirrorActiveSession()
    {
        var s = _activeSession;

        RdpPhase = s?.Phase ?? "idle";
        RdpProgress = s?.Progress ?? 0;
        RdpTotal = s?.Total ?? 0;
        RdpElapsedSeconds = s?.ElapsedSeconds ?? 0;
        RdpCurrentTask = s?.TaskDisplay ?? "－";
        RdpHeartbeatText = s?.HeartbeatText ?? "－";
        RdpIsStale = s?.IsStale ?? false;
        RdpStatusText = s?.StatusText ?? "未连接";

        // 面板与进度区是两套绑定，但数据同源 —— 任何一次镜像都要顺手通知面板
        RaisePanelChanged();
    }

    // ---------------- 状态面板（主页状态卡） ----------------

    /// <summary>
    /// 状态面板的状态文案。
    ///
    /// <para>**为什么不能直接绑 <see cref="StatusText"/>**：那套属性（`StatusText` /
    /// `CurrentTaskName` / `ElapsedText` / `ProgressText`）只由本地执行的 `ScriptRunner` 回调写入，
    /// 而远程通道的进度全落在 <see cref="RdpChannelSession"/> 里、从不回灌 ——
    /// 于是"跑远程任务时面板一直是空闲 / 00:00 / - / 0 / 0"（真机实测过）。</para>
    ///
    /// <para>这里统一按"本轮有几块"取值：单块就是那一块（观感与改造前一致），
    /// 多块给整轮聚合（一块的数字代表不了整轮）。</para>
    /// </summary>
    public string PanelStatusText
    {
        get
        {
            if (_sessions.Count == 0)
            {
                return StatusText;   // 还没跑过任何一轮：沿用本地面板（空闲 / 已完成…）
            }

            if (_sessions.Count == 1)
            {
                return _sessions[0].StatusText;
            }

            if (!IsRunning)
            {
                if (_lastRunAbnormal)
                {
                    return "已完成（有异常）";
                }

                // 被手动停止的一轮：说"已完成"是在骗人（进度条还停在一半）
                return _lastRunStopped ? "已停止" : "已完成";
            }

            return $"执行中（{_runBatch.PendingCount} 块）";
        }
    }

    /// <summary>面板上的"当前任务"：多块并行时跟着正在展示的那条通道走。</summary>
    public string PanelCurrentTask
    {
        get
        {
            if (_sessions.Count == 0)
            {
                return CurrentTaskName;
            }

            return _sessions.Count == 1
                ? _sessions[0].TaskDisplay
                : _activeSession?.TaskDisplay ?? "－";
        }
    }

    /// <summary>面板上的"耗时"：多块并行时取整轮的墙钟时间。</summary>
    public string PanelElapsedText
    {
        get
        {
            if (_sessions.Count == 0)
            {
                return ElapsedText;
            }

            if (_sessions.Count == 1)
            {
                return _sessions[0].ElapsedText;
            }

            if (_runStartedAt == default)
            {
                return "00:00";
            }

            var end = _runEndedAt ?? DateTimeOffset.Now;
            var seconds = (int)(end - _runStartedAt).TotalSeconds;
            return FormatHelper.FormatSeconds(Math.Max(0, seconds));
        }
    }

    /// <summary>面板上的"进度"：多块并行时给各块之和。</summary>
    public string PanelProgressText
    {
        get
        {
            if (_sessions.Count == 0)
            {
                return ProgressText;
            }

            if (_sessions.Count == 1)
            {
                return $"{_sessions[0].Progress} / {_sessions[0].Total}";
            }

            var done = _sessions.Sum(s => s.Progress);
            var total = _sessions.Sum(s => s.Total);
            return $"合计 {done} / {total}";
        }
    }

    /// <summary>本地执行组（未分配通道的那批任务；本轮没有本地任务时为 null）。</summary>
    private RdpChannelSession? LocalGroup => _sessions.FirstOrDefault(s => !s.IsRemote);

    /// <summary>
    /// 上一轮（多块并行时是整轮）是否出现过异常。
    ///
    /// <para>给右侧执行状态栏的状态点亮红灯用 —— 面板文案里虽然也播了「（有异常）」，
    /// 但状态栏那么窄，一行字经常被截掉半句，色点比文字先被看到。</para>
    /// </summary>
    public bool PanelHasAbnormal => _lastRunAbnormal;

    /// <summary>
    /// 异常原因的第一条（状态栏正文）。空串 = 没有可显示的原因。
    ///
    /// <para>「已完成（有异常）」只是结论。用户看到它之后的下一个问题是"哪儿异常了"，
    /// 所以状态栏必须跟一句具体原因（哪条通道、哪个任务、为什么）。</para>
    /// </summary>
    public string PanelAbnormalReason =>
        _lastRunAbnormalReasons.Count > 0 ? _lastRunAbnormalReasons[0] : string.Empty;

    /// <summary>除第一条之外还剩几条（状态栏次级提示）。空串 = 只有一条。</summary>
    public string PanelAbnormalMoreText => _lastRunAbnormalReasons.Count > 1
        ? $"另有 {_lastRunAbnormalReasons.Count - 1} 条，详见运行日志"
        : string.Empty;

    /// <summary>全部异常原因（换行拼接），给状态栏的悬浮提示用。</summary>
    public string PanelAbnormalDetail => string.Join(Environment.NewLine, _lastRunAbnormalReasons);

    /// <summary>
    /// 面板四项都是计算属性，值来自各通道会话 —— 任何一个块的状态变了都要整体通知一次。
    /// （属性名要写全：计算属性没法用"某个字段变了"来推断。）
    /// </summary>
    private void RaisePanelChanged()
    {
        OnPropertyChanged(nameof(PanelStatusText));
        OnPropertyChanged(nameof(PanelCurrentTask));
        OnPropertyChanged(nameof(PanelElapsedText));
        OnPropertyChanged(nameof(PanelProgressText));
        OnPropertyChanged(nameof(PanelHasAbnormal));
        OnPropertyChanged(nameof(PanelAbnormalReason));
        OnPropertyChanged(nameof(PanelAbnormalMoreText));
        OnPropertyChanged(nameof(PanelAbnormalDetail));
        OnPropertyChanged(nameof(CurrentTaskDisplay));
        OnPropertyChanged(nameof(IsRunFocus));
    }

    /// <summary>是否正在连接 / 等待目标会话。</summary>
    public bool IsRdpBusy
    {
        get => _isRdpBusy;
        private set
        {
            if (SetProperty(ref _isRdpBusy, value))
            {
                NotifyRdpCommands();
            }
        }
    }

    public string RdpStatusText
    {
        get => _rdpStatusText;
        private set => SetProperty(ref _rdpStatusText, value);
    }

    public string RdpPhase
    {
        get => _rdpPhase;
        private set
        {
            if (SetProperty(ref _rdpPhase, value))
            {
                OnPropertyChanged(nameof(RdpIsActive));
            }
        }
    }

    public bool RdpIsActive => _rdpPhase is "running";

    public string RdpCurrentTask
    {
        get => _rdpCurrentTask;
        private set => SetProperty(ref _rdpCurrentTask, value);
    }

    public int RdpProgress
    {
        get => _rdpProgress;
        private set => SetProperty(ref _rdpProgress, value);
    }

    public int RdpTotal
    {
        get => _rdpTotal;
        private set => SetProperty(ref _rdpTotal, value);
    }

    /// <summary>当前任务已运行秒数（由 Agent 每次心跳回传）。</summary>
    public int RdpElapsedSeconds
    {
        get => _rdpElapsedSeconds;
        private set
        {
            if (SetProperty(ref _rdpElapsedSeconds, value))
            {
                OnPropertyChanged(nameof(RdpElapsedText));
            }
        }
    }

    public string RdpElapsedText => FormatHelper.FormatSeconds(RdpElapsedSeconds);

    /// <summary>心跳描述，例如「3 秒前」「已失联 8 分 12 秒」。</summary>
    public string RdpHeartbeatText
    {
        get => _rdpHeartbeatText;
        private set => SetProperty(ref _rdpHeartbeatText, value);
    }

    /// <summary>Agent 是否已停止回传心跳（会话断开 / 代理被终止时的典型表现）。</summary>
    public bool RdpIsStale
    {
        get => _rdpIsStale;
        private set => SetProperty(ref _rdpIsStale, value);
    }

    public string RdpReadinessText
    {
        get => _rdpReadinessText;
        private set => SetProperty(ref _rdpReadinessText, value);
    }

    public string RdpSessionSummary
    {
        get => _rdpSessionSummary;
        private set => SetProperty(ref _rdpSessionSummary, value);
    }

    /// <summary>
    /// 会话代理状态文案：区分「还没部署」「已部署但当前不在线」「已部署且在线」。
    /// 与 <see cref="RdpReadinessText"/> 分开呈现 —— 环境就绪 ≠ 代理在跑，两件事别混在一起。
    /// </summary>
    public string RdpAgentStatusText
    {
        get => _rdpAgentStatusText;
        private set => SetProperty(ref _rdpAgentStatusText, value);
    }

    /// <summary>
    /// 当前要操作的指令桥。
    ///
    /// M1（桥实例化）阶段仍等价于"单通道"：按配置里的桥目录 + 目标账户解析出目录，
    /// 与目标会话里代理自己算出来的目录一致；M3 引入 RdpChannelSession 后，
    /// 这里会换成按通道取（<see cref="RdpBridge.ForChannel"/>）。
    /// </summary>
    private RdpBridge Bridge => RdpBridge.For(RdpChannelPaths.Resolve(RdpSettings.BridgePath, RdpSettings.TargetUser));

    public string RdpBridgePath => Bridge.BridgeDir;

    /// <summary>当前目标是不是本机（决定界面上哪些按钮有意义）。</summary>
    public bool RdpTargetIsLocal => RdpTargets.IsLocal(RdpSettings.TargetHost);

    // ---------------- 命令 ----------------

    public ICommand DeployAgentCommand => _deployAgentCommand ??= new RelayCommand(DeployRdpAgent);

    public ICommand RemoveAgentCommand => _removeAgentCommand ??= new RelayCommand(RemoveRdpAgent);

    public ICommand ConnectAndRunCommand =>
        _connectAndRunCommand ??= new AsyncRelayCommand(ConnectAndRunAsync, () => !IsRunning && !IsRdpBusy);

    public ICommand DisconnectSessionCommand =>
        _disconnectSessionCommand ??= new RelayCommand(DisconnectTargetSession);

    public ICommand LogoffSessionCommand => _logoffSessionCommand ??= new RelayCommand(LogoffTargetSession);

    public ICommand RefreshRdpCommand => _refreshRdpCommand ??= new RelayCommand(RefreshRdpReadiness);

    public ICommand OpenBridgeFolderCommand => _openBridgeFolderCommand ??= new RelayCommand(() => Bridge.OpenBridgeFolder());

    private void NotifyRdpCommands()
    {
        _connectAndRunCommand?.RaiseCanExecuteChanged();
        _deployAgentCommand?.RaiseCanExecuteChanged();
        _removeAgentCommand?.RaiseCanExecuteChanged();
        _disconnectSessionCommand?.RaiseCanExecuteChanged();
        _logoffSessionCommand?.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(CanConnectSurface));
    }

    // ---------------- 预检与凭据 ----------------

    /// <summary>全局预检的请求序号。连续触发时只有最后一次探测能落地。</summary>
    private int _rdpReadinessRequestSeq;

    /// <summary>统计刷新的请求序号。轮询与手动刷新并发时只让最后一次落地。</summary>
    private int _statsRequestSeq;

    /// <summary>
    /// 全局（设置页那组 target_*）预检。与 <see cref="RefreshChannelReadiness"/> 同一条纪律：
    /// 探测里有 <c>net user</c> / <c>schtasks /query</c> / WTS / 凭据管理器，
    /// 同步跑在 UI 线程会把「连接」「断开」「注销」「部署代理」这些按钮冻住约一秒。
    /// </summary>
    public void RefreshRdpReadiness()
    {
        var seq = ++_rdpReadinessRequestSeq;
        var host = RdpSettings.TargetHost;
        var user = RdpSettings.TargetUser;
        var credentialSaved = RdpSettings.CredentialSaved;
        var bridgePath = RdpSettings.BridgePath;

        _ = ProbeAndApplyRdpReadinessAsync(seq, host, user, credentialSaved, bridgePath);
    }

    private async Task ProbeAndApplyRdpReadinessAsync(
        int seq, string host, string user, bool credentialSaved, string? bridgePath)
    {
        try
        {
            var (readiness, session) = await Task.Run(() =>
            {
                var result = ChannelReadinessProbe.CheckReadiness(host, user, credentialSaved, bridgePath);
                var found = result.IsLocal ? RdpSessionService.FindSession(user) : null;
                return (result, found);
            });

            // ⚠️ await 之后不保证回到 UI 线程，必须显式投递。
            EnqueueUi(() =>
            {
                if (seq != _rdpReadinessRequestSeq) return;
                ApplyRdpReadiness(host, readiness, session);
            }, operation: "publish-rdp-readiness");
        }
        catch (Exception ex)
        {
            FailureLog.Write("rdp.readiness", ex, code: seq);
            AppendLog($"[远程桌面] 预检失败：{ex.GetType().Name}: {ex.Message}");
            EnqueueUi(() =>
            {
                if (seq != _rdpReadinessRequestSeq) return;
                RdpReadinessText = "预检失败，请稍后重试。";
            }, operation: "publish-rdp-readiness-failure");
        }
    }

    private void ApplyRdpReadiness(string host, RdpReadiness readiness, RdpSessionInfo? session)
    {
        var notes = new List<string>();
        if (readiness.EditionNote.Length > 0)
        {
            notes.Add(readiness.EditionNote);
        }

        notes.AddRange(readiness.Notes);

        if (readiness.IsLocal)
        {
            RdpSessionSummary = session is null
                ? "目标账户当前没有会话"
                : $"会话 {session.Id} · {session.UserName} · {session.StateText}";
        }
        else
        {
            RdpSessionSummary = $"远程主机 {RdpTargets.Normalize(host)}：会话状态无法在本机枚举";
        }

        RdpReadinessText = readiness.Problems.Count == 0
            ? (notes.Count == 0 ? "环境就绪，可以连接。" : $"环境就绪，可以连接。（{string.Join("；", notes)}）")
            : string.Join("；", readiness.Problems);

        RdpAgentStatusText = DescribeAgentStatus(readiness);

        RdpSettings.CredentialSaved = readiness.CredentialSaved;
        OnPropertyChanged(nameof(RdpBridgePath));
        OnPropertyChanged(nameof(RdpTargetIsLocal));
    }

    /// <summary>
    /// 把"已部署"（静态：快捷方式在不在）与"在线"（运行期：代理此刻在不在跑）拆成两类文案。
    /// 两者的下一步动作完全不同：没部署要去部署，已部署但不在线要注销目标账户后重新连接。
    /// </summary>
    private static string DescribeAgentStatus(RdpReadiness readiness)
    {
        if (!readiness.IsLocal)
        {
            return "远程主机：代理是否在线需在对方机器上确认";
        }

        if (!readiness.AgentPayloadPresent)
        {
            return "尚未部署会话代理（点「部署会话代理」）";
        }

        // 三件事必须分开说，因为下一步动作不同：
        //   副本在不在 → 不在要重新铺；自启缺哪条 → 只补任务；在线与否 → 要重新登录目标账户。
        var parts = new List<string> { "程序副本已就位" };
        parts.Add(readiness.AgentAutoStartReady
            ? "登录自启已覆盖全部通道"
            : $"登录自启缺失：{readiness.AgentAutoStartMissing}");
        parts.Add(readiness.AgentOnline
            ? "当前在线"
            : "当前不在线（目标账户未登录，或代理未随会话启动）");

        return string.Join(" · ", parts);
    }

    /// <summary>保存目标账户凭据到 Windows 凭据管理器。密码只进内存，不写配置文件。</summary>
    public void SaveRdpCredential(string password)
    {
        if (string.IsNullOrWhiteSpace(RdpSettings.TargetUser))
        {
            _ = DialogHelper.ShowMessageAsync("提示", "请先填写目标账户名。");
            return;
        }

        if (password.Length == 0)
        {
            _ = DialogHelper.ShowMessageAsync("提示", "请填写目标账户的登录密码。");
            return;
        }

        if (!RdpSessionService.SaveCredential(RdpSettings.TargetHost, RdpSettings.TargetUser, password, out var message))
        {
            _ = DialogHelper.ShowMessageAsync("保存失败", message);
            return;
        }

        // 存进去要能取回来才作数：内嵌客户端连接时是靠取回密码来登录的（按主机 + 账户取）
        if (RdpSessionService.TryLoadPassword(RdpSettings.TargetHost, RdpSettings.TargetUser) is null)
        {
            _ = DialogHelper.ShowMessageAsync("保存异常",
                "凭据写入了，但读不回来，系统远程桌面可能登录失败。\n\n" +
                "常见原因是凭据管理器被组策略限制。");
            AppendLog("警告：凭据保存后无法读回，远程桌面可能无法自动登录。");
        }

        RdpSettings.CredentialSaved = true;
        RdpSessionService.PendingPassword = password;
        if (!_agentSessions.RefreshKey(ChannelFromSettings(), password))
        {
            AppendLog($"警告：目标账户「{RdpSettings.TargetUser}」的代理密钥更新失败，需要重新部署会话代理。");
            _ = DialogHelper.ShowMessageAsync(
                "代理密钥未更新",
                $"「{RdpSettings.TargetUser}」的登录密码已保存，但会话代理的连接密钥没能更新"
                + "（多半是 ProgramData 下的目录权限被改过）。\n\n"
                + "在这个问题解决之前，目标账户登录后代理会因认证失败而连不上主控，"
                + "界面看起来就像「代理没启动」。\n\n"
                + "处理办法：检查 %ProgramData%\\Yomori\\rdp 的权限后，重新部署会话代理。");
        }
        SaveConfig();
        AppendLog($"已保存目标账户「{RdpSettings.TargetUser}」的凭据（目标主机 {RdpTargets.Normalize(RdpSettings.TargetHost)}，存于 Windows 凭据管理器，配置文件不保存密码）。");
        RefreshRdpReadiness();
    }

    public void ClearRdpCredential()
    {
        RdpSessionService.DeleteCredential(RdpSettings.TargetHost, RdpSettings.TargetUser);
        RdpSessionService.PendingPassword = null;
        RdpSettings.CredentialSaved = false;
        SaveConfig();
        AppendLog("已删除保存的目标账户凭据。");
        RefreshRdpReadiness();
    }

    private void DeployRdpAgent()
    {
        _ = SafeDeployAsync();

        // 手动按钮是 fire-and-forget：异常必须自己接住，未观察异常会掀掉进程
        async Task SafeDeployAsync()
        {
            try
            {
                await DeployAgentAsync(showDialogs: true);
            }
            catch (Exception ex)
            {
                FailureLog.Write("rdp.deploy-agent", ex);
                EnqueueUi(() =>
                {
                    AppendLog($"[远程桌面] 会话代理部署异常：{ex.Message}");
                    RdpStatusText = "会话代理部署失败";
                    IsRdpBusy = false;
                    RefreshRdpReadiness();
                }, operation: "publish-agent-deploy-failure");
            }
        }
    }

    /// <summary>
    /// 部署会话代理：重活在线程池，界面状态一律经 <see cref="RunOnUiThreadAsync"/> 收口，
    /// 返回值可等待 —— 「开始执行前闸门」要等部署做完才继续连接通道。
    ///
    /// <para>showDialogs=false 供闸门用：不能让完成/失败弹窗在这里自己弹（会和随后连接流程
    /// 抢 ContentDialog 闸门），回执统一由闸门流程给；手动点按钮仍保留原来的完成/失败弹窗。</para>
    /// </summary>
    private async Task<(bool Ok, string Message)> DeployAgentAsync(bool showDialogs)
    {
        await RunOnUiThreadAsync(() =>
        {
            // 首次部署要把整个程序（约 140MB）复制到公共目录，同步做会卡住界面
            IsRdpBusy = true;
            RdpStatusText = "正在部署会话代理（首次会复制程序文件，稍等）…";
            AppendLog("正在部署会话代理：把程序复制到所有用户都能访问的公共目录，"
                + "并按配置里的每条通道注册登录自启任务…");
        });

        var bridge = RdpSettings.BridgePath;
        // 目标账户要带上：部署前要判断它那个常驻代理是不是正在跑任务（跑着就不能动）
        var targetUser = RdpSettings.TargetUser;
        // 计划任务的 --connect: 端口；没分配时部署会退回普通权限的 .lnk 并说明原因
        var agentPort = RdpSettings.TargetAgentPort;

        var (ok, message) = await Task.Run(() =>
        {
            var deployed = RdpSessionService.DeployAgent(
                out var text, bridge, targetUser, agentPort);
            return (Ok: deployed, Message: text);
        });

        await RunOnUiThreadAsync(() =>
        {
            if (ok)
            {
                AppendLog($"会话代理：{Flatten(message)}");
                RdpStatusText = NeedReloginAfterDeploy(message)
                    ? "会话代理已部署（目标账户需注销重连才生效）"
                    : "会话代理已部署";
                if (showDialogs)
                {
                    ReportAgentDeployed(message);
                }
            }
            else
            {
                // 失败原因可能是文件被占用 / PowerShell 报错 / 真的缺管理员权限。
                // 不再替用户下"就是缺权限"的结论 —— message 里已经带了真实报错和判断依据。
                AppendLog($"[远程桌面] 会话代理部署失败：{Flatten(message)}");
                RdpStatusText = "会话代理部署失败";
                if (showDialogs)
                {
                    _ = DialogHelper.ShowMessageAsync("部署失败", message);
                }
            }

            IsRdpBusy = false;
            RefreshRdpReadiness();
        });

        return (ok, message);
    }

    /// <summary>把多行报文压成一行 —— 日志是按行写的，带换行的字符串会把日志切乱。</summary>
    private static string Flatten(string text) =>
        string.IsNullOrEmpty(text)
            ? string.Empty
            : text.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');

    /// <summary>部署报文里是否带着「旧代理已被结束 / 需要注销重连」的信号。</summary>
    private static bool NeedReloginAfterDeploy(string message)
    {
        var detail = Flatten(message);

        // "已结束 N 个正在运行的旧会话代理" 和 "需注销目标账户后重新连接" 是同一个信号：
        // 文件换了、旧进程没了，只有重新登录才会把新程序拉起来。
        return detail.Contains("已结束") || detail.Contains("注销");
    }

    /// <summary>
    /// 「部署会话代理」的成功回执。
    ///
    /// 为什么成功也必须说话：这个按钮"换了程序才点一次"，但点完原先只做两件事 ——
    /// 往运行日志里追一行、改一个**通道页上根本看不到**的 <c>RdpStatusText</c>。
    /// 于是用户看到的就是"点了完全没反应"，只能来问到底成没成（2026-09-27 真机）。
    /// 而失败反而是弹窗的 —— 一静一响，正好把"部署好了"和"没点上"混成同一个体感。
    ///
    /// 返回值：本次部署是否结束了正在跑的旧代理。是的话程序副本虽然换了，
    /// 内存里那个旧进程已经不在了，得等目标账户重新登录才会拉起新副本。
    /// </summary>
    private static bool ReportAgentDeployed(string message)
    {
        var detail = Flatten(message);
        var needRelogin = NeedReloginAfterDeploy(message);

        // 2026-12-01：措辞跟着实现改 —— 自启的主路径是计划任务（按通道一条），
        // 不再是"公共启动目录里的快捷方式"。写错了会让人去启动目录里找一个不存在的东西。
        var body = "程序副本已就位，登录自启任务已按通道注册好。\n\n"
            + (detail.Length > 0 ? detail : "（无附加说明）");

        if (needRelogin)
        {
            body += "\n\n注意：旧代理进程已经不在运行了。目标账户需要走一次「注销目标账户」再重新连接 —— "
                + "代理只在登录那一刻由登录自启任务拉起，直接重连旧会话不会换上新程序。";
        }

        _ = DialogHelper.ShowMessageAsync("会话代理部署完成", body);
        return needRelogin;
    }

    private void RemoveRdpAgent()
    {
        var ok = RdpSessionService.RemoveAgent(out var message);
        AppendLog($"会话代理：{Flatten(message)}");
        RdpStatusText = ok ? "会话代理已移除" : "移除代理未完成";
        _ = DialogHelper.ShowMessageAsync(ok ? "会话代理已移除" : "移除代理未完成", Flatten(message));
        RefreshRdpReadiness();
        // 预检卡里要看到这次动作的结果（属性与实时判据分开，见 ChannelAgentActionText）
        ChannelAgentActionText = ok
            ? "上次操作：会话代理已移除（副本与登录自启任务都已清掉）"
            : "上次操作：移除代理未完成 —— " + Flatten(message);
    }

    private void DisconnectTargetSession()
    {
        if (!RdpTargets.IsLocal(RdpSettings.TargetHost))
        {
            _ = DialogHelper.ShowMessageAsync("提示",
                $"目标是远程主机 {RdpTargets.Normalize(RdpSettings.TargetHost)}，断开操作只能在目标机器上执行（或用任务结束后的「断开会话」收尾方式）。");
            return;
        }

        // FindSession + DisconnectSession 走 WTS，交给后台；界面反馈由 Async 版搬回 UI 线程。
        _ = DisconnectTargetSessionAsync(RdpSettings.TargetUser);
    }

    private void LogoffTargetSession()
    {
        if (!RdpTargets.IsLocal(RdpSettings.TargetHost))
        {
            _ = DialogHelper.ShowMessageAsync("提示",
                $"目标是远程主机 {RdpTargets.Normalize(RdpSettings.TargetHost)}，注销操作只能在目标机器上执行（或用任务结束后的「注销用户」收尾方式）。");
            return;
        }

        // 【防护】RdpIsActive / IsRdpBusy 是 UI 状态，必须在 UI 线程读，结论传给后台流程；
        // 这个按钮紧挨着「连接并执行」，正在跑任务时误点的代价很大。
        var needConfirm = RdpIsActive || IsRdpBusy;
        _ = LogoffTargetSessionAsync(RdpSettings.TargetUser, needConfirm);
    }

    private async Task LogoffTargetSessionAsync(string user, bool needConfirm)
    {
        RdpSessionInfo? session;
        try
        {
            // FindSession 走 WTS 枚举，丢线程池。
            session = await Task.Run(() => RdpSessionService.FindSession(user));
        }
        catch (Exception ex)
        {
            FailureLog.Write("rdp-session.find-logoff-target", ex, level: FailureLog.Level.Warning, localOnly: true);
            AppendLog($"[远程桌面] 查找目标会话失败：{ex.Message}");
            return;
        }

        EnqueueUi(() =>
        {
            if (session is null)
            {
                _ = DialogHelper.ShowMessageAsync("提示", "找不到目标账户的会话，可能尚未连接或已注销。");
                return;
            }

            if (needConfirm)
            {
                _ = ConfirmLogoffWhileRunningAsync(session.Id);
                return;
            }

            _ = DoLogoffSessionAsync(session.Id);
        }, operation: "confirm-target-logoff");
    }

    private async Task DoLogoffSessionAsync(uint sessionId)
    {
        try
        {
            var message = await Task.Run(() =>
            {
                RdpSessionService.LogoffSession(sessionId, out var m);
                return m;
            });
            EnqueueUi(() =>
            {
                AppendLog(message);
                RefreshRdpReadiness();
            }, operation: "publish-session-logoff");
        }
        catch (Exception ex)
        {
            FailureLog.Write("rdp-session.logoff-target", ex, level: FailureLog.Level.Warning, localOnly: true);
            AppendLog($"[远程桌面] 注销会话失败：{ex.Message}");
        }
    }

    /// <summary>任务还在跑时的注销确认。选「取消」则什么都不做。</summary>
    private async Task ConfirmLogoffWhileRunningAsync(uint sessionId)
    {
        try
        {
            var result = await DialogHelper.ShowMessageAsync(
                "确认注销目标账户？",
                $"目标账户「{RdpSettings.TargetUser}」的会话里还有任务在跑：\n" +
                $"　　{RdpCurrentTask}（{RdpProgress} / {RdpTotal}，已运行 {RdpElapsedText}）\n\n" +
                "注销会销毁该会话，会话里的代理与脚本进程会被系统一并终止，任务就此中断、进度也无法再回传。\n\n" +
                "如果只是想关掉远程桌面窗口、让任务继续在后台跑，请改用「断开目标会话」——" +
                "断开会保留会话和进程。",
                closeText: "取消",
                primaryText: "仍要注销");

            if (result != Microsoft.UI.Xaml.Controls.ContentDialogResult.Primary)
            {
                AppendLog("已取消注销目标账户。");
                return;
            }

            RdpSessionService.LogoffSession(sessionId, out var message);
            AppendLog(message);
            RefreshRdpReadiness();
        }
        catch (Exception ex)
        {
            FailureLog.Write("rdp-session.confirm-logoff", ex, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            AppendLog($"注销确认对话框失败：{ex.Message}");
        }
    }

    // ---------------- 主流程：连接并执行 ----------------

    /// <summary>
    /// 「连接并执行」单通道入口（远程页的按钮走这里）：用设置页那组 target_host / target_user /
    /// bridge_path 合成一个临时通道，再走与多通道**完全相同**的路径 ——
    /// 免得单通道与多通道各有一套实现，日后改一处漏一处。
    /// </summary>
    public async Task ConnectAndRunAsync()
    {
        var channel = ChannelFromSettings();
        var plan = RdpChannelPlanner.Plan(Tasks, null, rdpEnabled: false);
        foreach (var skipped in plan.Skipped)
        {
            AppendLog($"[任务] {skipped.Describe()}");
        }
        var tasks = plan.LocalTasks;

        if (TaskCompatibilityGuard.FirstEnabledIssue(tasks) is { } blocked)
        {
            LogCompatibilityRejection("connect-and-run", blocked);
            await DialogHelper.ShowMessageAsync("任务无法执行", blocked.Reason);
            return;
        }
        if (!ValidateChannel(channel, tasks) || !await EnsureChannelAgentsAsync(new[] { channel })) return;

        Task run = Task.CompletedTask;
        await RunOnUiThreadAsync(() =>
        {
            if (IsRunning || IsRdpBusy || GetAgentTarget(channel) != GetAgentTarget(ChannelFromSettings())) return;

            var session = CreateRunSession(channel, tasks.Count);
            var previous = _sessions.FindIndex(candidate => candidate.IsRemote &&
                string.Equals(candidate.ChannelId, channel.Id, StringComparison.OrdinalIgnoreCase));
            if (previous >= 0) _sessions[previous] = session;
            else _sessions.Add(session);
            BeginRunBatch();
            _runObserver.Register(_runBatch, session, "connect-and-run");
            RunCompletionStep("run.set-running", _runBatch.Id, () => IsRunning = true);
            RunCompletionStep("run.select-settings-channel", _runBatch.Id, () => ActiveSession = session);
            RunCompletionStep("run.publish-settings-channel", _runBatch.Id, RaiseSessionsChanged);
            if (RunCompletionStep("dispatch.start-polling", _runBatch.Id, StartRdpPolling))
                run = RunChannelAsync(session, tasks);
            else FinishScopeStartup(session, "无法启动通道状态轮询", _runBatch.Id, commandId: null);
        });
        await run;
    }

    /// <summary>
    /// 把设置页那一组单通道配置（target_* / bridge_path / session_finish / 分辨率）合成一个通道。
    /// 用固定 id，便于日志与去重识别；参数已被 <see cref="RdpChannel"/> 的 setter 规整过。
    /// </summary>
    /// <summary>
    /// 按账户名找通道：先找通道列表，找不到再看设置页那一份（单通道旧布局）。
    /// 账户比对用裸名（去 <c>机器名\</c>），因为代理上报的是它自己的用户名。
    /// </summary>
    private RdpChannel? FindChannelForUser(string? user)
    {
        var bare = BareUserName(user);
        if (bare.Length == 0) return null;

        foreach (var channel in Config.Rdp.Channels)
        {
            if (channel is null) continue;
            if (string.Equals(BareUserName(channel.User), bare, StringComparison.OrdinalIgnoreCase))
            {
                return channel;
            }
        }

        var settings = ChannelFromSettings();
        return string.Equals(BareUserName(settings.User), bare, StringComparison.OrdinalIgnoreCase)
            ? settings
            : null;
    }

    private static string BareUserName(string? user)
    {
        var text = (user ?? string.Empty).Trim();
        var slash = text.LastIndexOf('\\');
        if (slash >= 0) text = text[(slash + 1)..];
        var at = text.IndexOf('@');
        if (at > 0) text = text[..at];
        return text;
    }

    private RdpChannel ChannelFromSettings() => new()
    {
        Id = SettingsChannelId,
        Name = "当前设置",
        Host = RdpSettings.TargetHost,
        User = RdpSettings.TargetUser,
        BridgePath = RdpSettings.BridgePath,
        AgentPort = RdpSettings.TargetAgentPort,
        CredentialSaved = RdpSettings.CredentialSaved,
        DesktopWidth = RdpSettings.DesktopWidth,
        DesktopHeight = RdpSettings.DesktopHeight,
    };

    /// <summary>
    /// 取该通道的执行网关。远程通道优先 TCP 会话；配置有问题（端口/密钥/凭据）时
    /// 退回文件桥对象只用于承载界面状态 —— 开跑闸门会先按在线判据拦下，不会写桥文件。
    /// </summary>
    private IRdpChannelGateway GatewayFor(RdpChannel? channel)
    {
        if (channel is null) return RdpBridge.ForChannel(null);
        return (IRdpChannelGateway?)_agentSessions.GetOrCreate(channel, waitForClose: !_dispatcher.HasThreadAccess) ?? RdpBridge.ForChannel(channel);
    }

    /// <summary>
    /// 把某条通道的状态镜像到界面（仅当它正在被展示）。
    ///
    /// 🔑 **收口在方法自己身上，不要指望调用方在 UI 线程**（2026-10-07 崩在这）。
    ///
    /// 现场栈（repo/logs/crash.log，17:21:17）：
    ///   RunChannelsAsync → RunChannelAsync → WaitForChannelReadyAsync
    ///   → MirrorSessionIfActive → MirrorActiveSession → RaisePanelChanged
    ///   → OnPropertyChanged → 某个 x:Bind 控件的 set_Text
    ///   → COMException 0x8001010E (RPC_E_WRONG_THREAD)，随后原生 AV 掀进程。
    ///
    /// 原因：<c>WaitForChannelReadyAsync</c> 里两处 <c>await Task.Run(...)</c>
    /// （等会话建立、等代理上线）都是**同步阻塞**的等待，续体落在线程池上；
    /// 后面紧跟的 <c>MirrorSessionIfActive</c> / <c>IsRdpBusy</c> / <c>RaisePanelChanged</c>
    /// 全都会触发 <c>x:Bind</c> 重新求值 → <c>TextBlock.set_Text</c>，
    /// 而 WinRT 对象只能在它所属的 UI 线程上碰。
    ///
    /// 为什么之前没炸：早先只有单通道，镜像发生在 <c>await</c> 之前；
    /// 改成多通道并行（<c>RunChannelsAsync</c>）后等待被包进了 async 方法，线程就变了。
    /// 所以**这不是"某处写漏了"，是所有 await Task.Run 之后的绑定刷新都得收口**。
    /// </summary>
    private void MirrorSessionIfActive(RdpChannelSession session)
    {
        if (!ReferenceEquals(_activeSession, session))
        {
            return;
        }

        if (_dispatcher.HasThreadAccess)
        {
            MirrorActiveSession();
            return;
        }

        // 非 UI 线程：只投递，不在这里等结果（调用点多在状态机里，阻塞会互相等死）。
        // 镜像只是"把当前值刷到界面"，晚一帧无所谓；真出错也不该炸掉状态机本身。
        if (!EnqueueUi(MirrorActiveSession, session.ChannelId))
        {
            AppendLog("[界面] 界面线程队列已关闭，本次状态镜像被丢弃（通常正在关窗口）。");
        }
    }

    /// <summary>
    /// 通道下发前的预检（原单通道版全部保留，只是配置来源从 RdpSettings 换成通道）。
    /// 返回 false 表示这条通道不该启动，原因已经通过对话框 / 日志说明过。
    /// </summary>
    private bool ValidateChannel(RdpChannel channel, IReadOnlyList<TaskConfig> tasks)
    {
        var tag = channel.DisplayName;
        var host = RdpTargets.Normalize(channel.Host);
        var user = channel.User;
        var isLocal = RdpTargets.IsLocal(host);

        if (tasks.Count == 0)
        {
            _ = DialogHelper.ShowMessageAsync("提示", $"通道「{tag}」没有启用的任务。");
            return false;
        }

        if (!TaskCompatibilityGuard.HasRunnableOrBlockedTask(tasks))
        {
            _ = DialogHelper.ShowMessageAsync("提示", "还没有设置可执行的脚本配置。");
            return false;
        }

        var readiness = RdpSessionService.CheckReadiness(host, user, channel.CredentialSaved, channel.BridgePath);

        if (isLocal && !readiness.UserExists)
        {
            _ = DialogHelper.ShowMessageAsync("无法连接",
                $"本机不存在账户「{user}」。\n请先在 Windows 里创建该账户，再回到这里连接。");
            return false;
        }

        if (!readiness.CredentialSaved)
        {
            _ = DialogHelper.ShowMessageAsync("无法连接",
                $"通道「{tag}」还没有保存目标账户的凭据（目标主机：{host}）。\n请先填写账户名与密码并保存。");
            return false;
        }

        if (isLocal && !readiness.RemoteDesktopEnabled)
        {
            _ = DialogHelper.ShowMessageAsync("无法连接", $"系统尚未开启远程桌面，通道「{tag}」无法连接。请先在目标机器的「设置 → 系统 → 远程桌面」里开启。");
            return false;
        }

        // 【2026-12-01 用户要求】开跑前**不再**因为"代理没连上"弹窗拦下。
        // 那个弹窗把"还没连"当成"没部署"，用户还得自己再点一次「连接本通道」；
        // 而连接通道本身就会把代理拉起来（登录自启任务）。
        // 现在的行为：直接连通道 → 等代理上线（最多 AgentOnlineTimeoutSeconds 秒）→ 才下发。
        // 超时才算失败，失败结论在 RunChannelAsync 里给（那里能写状态与完整排查提示）。
        return true;
    }

    /// <summary>
    /// 在**一条通道**上执行一批任务：下发指令 → 建立/复用会话 → 等代理上线 →
    /// 之后交给 1Hz 轮询按通道收尾。
    ///
    /// 多通道并行时，每条通道各跑一份本方法（互不阻塞）；通道内部的任务仍按 order 串行
    /// —— 那是代理侧 <c>ScriptRunner</c> 的事，与主控端无关。
    /// </summary>
    /// <summary>
    /// 本轮是否已请求全部停止。
    /// </summary>
    private bool _runAbortRequested => _runBatch.AbortRequested;

    /// <summary>串行检查和修复通道代理，避免并发覆盖同一条计划任务。</summary>
    private readonly System.Threading.SemaphoreSlim _channelAgentPreflight = new(1, 1);

    /// <summary>
    /// 可中止的等待（连接前等待用）。按 200ms 切片检查中止标志，返回 true = 被中止。
    ///
    /// <para>不能 <c>Thread.Sleep</c>：<c>RunChannelAsync</c> 的续体可能落在 UI 线程上，
    /// 同步阻塞会冻界面。也不能不检查标志：那样点「停止」要等整段等待走完才响应。</para>
    /// </summary>
    private async Task<bool> WaitAbortableAsync(RdpChannelSession session, int seconds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(Math.Max(0, seconds));
        while (DateTime.UtcNow < deadline)
        {
            if (session.StopBeforeCommand)
            {
                return true;
            }

            var remainMs = (int)Math.Min(200, Math.Max(1, (deadline - DateTime.UtcNow).TotalMilliseconds));
            await Task.Delay(remainMs).ConfigureAwait(true);
        }

        return session.StopBeforeCommand;
    }

    /// <summary>
    /// 下发后等代理回 ack（最多 1.5 秒）。
    ///
    /// <para>三条边界：</para>
    /// <para>① 等不到 **不算失败**。代理可能只是慢，或 ack 帧在断线上丢了；此时照常等状态推送，
    /// 与改动前一致 —— 不能因为没回执就把一条正常通道掐掉。</para>
    /// <para>② 收到 <c>ok=false</c> 必须当场终止这条通道。代理明确说了"这条指令我没接"，
    /// 界面还显示"运行中"的话，用户看到的是"点了没反应"，之后的事件也全对不上。</para>
    /// <para>③ 文案要说清是"上一批还在跑"，不是笼统的"下发失败" —— 用户该做的是等它跑完
    /// 或点停止，而不是去查网络。</para>
    ///
    /// <para>矩阵 8.4 的「ack 丢失后重复开跑」正是这个场景：第一次的 ack 丢了，界面像没跑，
    /// 用户又点一次，代理按 busy 整条拒收。</para>
    /// </summary>
    private enum CommandAcceptance
    {
        Accepted,
        Rejected,
        Unknown,
    }

    private readonly record struct CommandAcceptanceObservation(CommandAcceptance Result, string FailureStage);

    private async Task<CommandAcceptanceObservation> ConfirmCommandAcceptedAsync(
        IRdpChannelGateway gateway, string tag, string commandId)
    {
        if (!gateway.SupportsAck)
        {
            FailureLog.Write("dispatch.ack-unsupported-continue", correlation: commandId,
                level: FailureLog.Level.Warning);
            return new(CommandAcceptance.Unknown, "ack-unsupported");
        }

        AckFrame? ack = null;
        var deadline = DateTime.UtcNow.AddMilliseconds(1500);
        while (DateTime.UtcNow < deadline)
        {
            try { ack = gateway.TryReadAck(commandId); }
            catch (Exception error)
            {
                FailureLog.Write("dispatch.ack-read-continue", error, commandId, level: FailureLog.Level.Warning);
                return new(CommandAcceptance.Unknown, "ack-read-error");
            }
            if (ack is not null)
            {
                break;
            }

            await Task.Delay(100).ConfigureAwait(true);
        }

        if (ack is null)
        {
            FailureLog.Write("dispatch.ack-timeout-continue", correlation: commandId);
            return new(CommandAcceptance.Unknown, "ack-timeout");
        }

        if (ack.Ok)
        {
            return new(CommandAcceptance.Accepted, string.Empty);
        }

        FailureLog.Write("dispatch.ack-rejected", correlation: commandId);
        AppendLog($"[通道：{tag}] ✗ 代理拒收了本批指令：上一轮任务还没结束（{commandId}）。");
        _ = DialogHelper.ShowMessageAsync("指令被拒收",
            $"通道「{tag}」的代理正在执行上一批任务，本批指令没有被接受。\n\n"
            + "常见成因是上一次点「开始」时回执丢失、界面看起来像没跑起来，于是又点了一次。\n\n"
            + "请等上一批结束，或先点「停止」再重新开始。");
        return new(CommandAcceptance.Rejected, "ack-rejected");
    }

    /// <summary>
    /// 目标会话里的代理能不能认"等待 / 收尾"任务（需要 ≥ 2.1.0）。
    ///
    /// <para>读的是会话刚上报的 `status.AgentVersion` —— 那是**正在跑的**代理自己报的，
    /// 比读安装目录里的 exe 属性更可靠（远程主机的安装目录主控端根本看不到）。</para>
    ///
    /// <para>读不到（还没跑过代理 / 文件缺失）按"未知"放行：无法判断时不该阻止用户执行，
    /// 真遇到旧代理会在结果里表现为"脚本路径为空，已跳过"，日志能看出来。</para>
    ///
    /// <returns>true 表示可以下发，false 表示版本不支持。</returns>
    /// </summary>
    private bool EnsureAgentSupportsTypedTasks(IRdpChannelGateway gateway, string tag)
    {
        const string minimum = "2.1.0";
        // TCP 通道优先读取当前活跃连接的握手版本（避免 TryReadStatus() 在新任务下发前为空，或命中旧连接残留缓存）；
        // 仅传统文件桥回退读取 status.AgentVersion。
        var reported = gateway is AgentSessionGateway tcpGateway
            ? tcpGateway.Server.AgentVersion
            : gateway.TryReadStatus()?.AgentVersion;

        if (string.IsNullOrWhiteSpace(reported))
        {
            AppendLog($"[通道：{tag}] 未读到目标会话的代理版本，按最新版处理。");
            return true;
        }

        if (AgentVersionInfo.IsAtLeast(reported, minimum))
        {
            return true;
        }

        AppendLog($"[通道：{tag}] 目标会话里的代理版本 {reported} 过旧（需 ≥ {minimum}）："
                  + "它不认等待 / 收尾任务，本轮不下发。请重新部署代理后再执行。");
        _ = DialogHelper.ShowMessageAsync("代理版本过旧",
            $"通道「{tag}」目标账户里运行的代理是 {reported}，新版的等待 / 收尾任务需要 ≥ {minimum}。\n\n" +
            "本轮这条通道不会下发。请在「通道管理」里重新部署代理（或重启目标会话让安装程序铺一次），再执行。");

        return false;
    }

    private async Task RunChannelAsync(RdpChannelSession session, IReadOnlyList<TaskConfig> tasks,
        ChannelLaunchPolicy policy = ChannelLaunchPolicy.Normal, CalendarLaunchContext? calendar = null)
    {
        // Reserve the command ID before preflight so every write fact can carry the real
        // batch, session instance and command owner without mutating session state early.
        var batch = _runBatch;
        var commandId = Guid.NewGuid().ToString("N")[..12];
        if (!batch.TryReserveLaunch(session, commandId))
        {
            // 重复准备不抢占原工作者；未取得任何授权的当前异常槽位必须收束，不无限等待。
            if (ReferenceEquals(batch, _runBatch) && batch.IsPending(session) && !batch.IsLaunchReserved(session))
            {
                if (calendar is not null) calendar.BatchId = batch.Id;
                try { await FinishStartupOnUiAsync(session, "通道启动失败", commandId, commandId: commandId); }
                finally { if (calendar is not null && !calendar.MayHaveSent) NoteCalendarNotSent(calendar, session, commandId); }
            }
            return;
        }
        if (calendar is not null) calendar.BatchId = batch.Id;
        try
        {
            AppendLog($"[通道：{session.DisplayName}] 批次 {_runBatch.Id} 准备执行指令 {commandId}。");
            // GatewayFor may return a file bridge for display when a listener cannot be acquired.
            // A later online check on a different TCP gateway must not authorize writes to that file bridge.
            if (session.Gateway is not AgentSessionGateway agentGateway || session.Channel is not { } owner)
            {
                await FinishStartupOnUiAsync(session, "代理端点尚未就绪，未下发，请稍后重试", commandId, commandId: commandId);
                return;
            }
            var lease = _agentSessions.TryAcquireLease(owner, agentGateway);
            if (lease is null)
            {
                await FinishStartupOnUiAsync(session, "代理端点已更换或关闭，未下发", commandId, commandId: commandId);
                return;
            }
            if (!session.TryAttachEndpointLease(lease))
            {
                lease.Dispose();
                return;
            }
            await RunChannelCoreAsync(batch, session, tasks, commandId, policy, calendar);
        }
        catch (Exception error)
        {
            var tracking = session.CommandId == commandId;
            FailureLog.Write(tracking ? "dispatch.channel-setup-after-send" : "dispatch.channel-start-exception", error, commandId);
            RunCompletionStep("dispatch.log-channel-start-exception", commandId, () =>
                AppendLog($"[通道：{session.DisplayName}] 启动指令 {commandId} 时出错（{error.GetType().Name}，0x{error.HResult:X8}）。"));
            if (!tracking) await FinishStartupOnUiAsync(session, "通道启动失败", commandId, commandId: commandId);
        }
        finally
        {
            if (calendar is not null && !calendar.MayHaveSent)
                NoteCalendarNotSent(calendar, session, commandId);
        }
    }

    private async Task RunChannelCoreAsync(RunBatch batch, RdpChannelSession session, IReadOnlyList<TaskConfig> tasks, string commandId,
        ChannelLaunchPolicy policy, CalendarLaunchContext? calendar)
    {
        var channel = session.Channel!;
        var gateway = session.Gateway;
        var tag = session.DisplayName;

        var host = RdpTargets.Normalize(channel.Host);
        var user = channel.User;
        var isLocal = RdpTargets.IsLocal(host);

        // 本通道本轮的执行顺序（收尾恒在末位，与 TaskScopePlanner 同口径）
        List<TaskConfig> snapshot;
        try { snapshot = RunHostActions.FreezeRemoteQueue(tasks); }
        catch (Exception error)
        {
            FailureLog.Write("dispatch.freeze-task-configuration", error, commandId);
            await FinishStartupOnUiAsync(session, "任务配置快照失败，未启动", commandId, commandId: commandId);
            return;
        }
        var orderedEnabled = RunHostActions.OrderEnabledRemoteTasks(snapshot);

        if (TaskCompatibilityGuard.FirstEnabledIssue(orderedEnabled) is { } blocked)
        {
            LogCompatibilityRejection("channel-dispatch", blocked);
            AppendLog($"[通道：{tag}] {blocked.Reason}");
            _ = DialogHelper.ShowMessageAsync("任务无法执行", blocked.Reason);
            await FinishStartupOnUiAsync(session, "包含不可执行的旧任务", commandId, commandId: commandId);
            return;
        }

        // 连接前等待：只有本通道首条启用任务是「等待任务 + 连接前」时才发生。
        // 必须放在写指令之前 —— 代理一拿到指令就会开跑，只有这里才配叫"连接前"。
        var preWaitOrder = 0;
        if (TaskTypeResolver.ShouldWaitBeforeConnect(orderedEnabled))
        {
            var first = orderedEnabled[0];
            var seconds = Math.Clamp(first.WaitSeconds, 0, 3600);
            preWaitOrder = first.Order;

            session.SetStatusText($"等待 {seconds} 秒（通道连接前）…");
            MirrorSessionIfActive(session);
            AppendLog($"[通道：{tag}] [等待] 连接前等待 {seconds} 秒，之后下发指令。");

            if (await WaitAbortableAsync(session, seconds))
            {
                AppendLog($"[通道：{tag}] [等待] 连接前等待被停止请求打断，本条通道不下发。");
                await FinishStartupOnUiAsync(session, "已停止", commandId, commandId: commandId);
                return;
            }

            // 等待期间代理文件或计划任务可能已被移除，建连或下发之前重新核验。
            if ((seconds > 0 && !(calendar is not null
                    ? (await CheckChannelAgentAsync(calendar.Target)).Ready
                    : await EnsureChannelAgentsAsync(new[] { channel }))) || session.StopBeforeCommand)
            {
                if (!session.StopBeforeCommand) FailureLog.Write("dispatch.agent-preflight-failed", correlation: commandId);
                await FinishStartupOnUiAsync(session, session.StopBeforeCommand ? "已停止" : "通道代理未就绪", commandId, commandId: commandId);
                return;
            }

            AppendLog($"[通道：{tag}] [等待] 连接前等待结束，开始下发指令。");
        }

        // 【点开始执行 = 直接连通道 → 等代理上线】2026-12-01 用户要求。
        // 代理没连上时不再弹窗拦下（见 ValidateChannel 末尾的说明），而是先把通道连起来，
        // 再等它上线；超过 AgentOnlineTimeoutSeconds 秒才判失败。
        // 顺序必须是"先连后发"：代理只认已经建立的会话，指令写早了根本送不到（WriteCommand 会直接失败）。
        var preConnected = false;
        if (calendar is not null)
        {
            Func<Task<string?>> connect = policy == ChannelLaunchPolicy.CalendarConnect
                ? () => BeginCalendarConnectionAsync(session, calendar, commandId)
                : () => Task.FromResult<string?>("跳过：会话代理已离线");
            var failure = await CalendarChannelPreparation.PrepareAsync(
                () => CalendarLaunchIssue(session, calendar),
                () => _agentSessions.IsOnline(channel),
                connect,
                () => WaitForAgentOnlineAsync(session, channel, tag, AgentOnlineTimeoutSeconds,
                    () => CalendarLaunchIssue(session, calendar, checkPlan: false) is null));
            if (failure is not null)
            {
                FailureLog.Write("calendar.connect-not-sent", correlation: commandId);
                AppendLog($"[通道：{tag}] {failure}；本轮未下发指令。");
                await FinishStartupOnUiAsync(session, session.StopBeforeCommand ? "已停止" : failure, commandId, commandId: commandId);
                return;
            }
        }
        else if (!_agentSessions.IsOnline(channel))
        {
            if (policy != ChannelLaunchPolicy.Normal)
            {
                await FinishStartupOnUiAsync(session, "跳过：会话代理已离线", commandId, commandId: commandId);
                return;
            }

            session.SetStatusText("正在连接通道…");
            MirrorSessionIfActive(session);
            AppendLog($"[通道：{tag}] 代理还没连上：先连接通道，最多等 {AgentOnlineTimeoutSeconds} 秒。");

            // 走「连接本通道」按钮同一条路径（mstscax / 内嵌 / mstsc 三种模式都由它分派），
            // 已经连上的会自己复用，不会重复建会话。
            await RunOnUiThreadAsync(() =>
            {
                if (channel.Id == SettingsChannelId) ConnectSurfaceNow(channel);
                else ConnectChannelSurfaceCore(channel);
            }, commandId);

            if (!await WaitForAgentOnlineAsync(session, channel, tag, AgentOnlineTimeoutSeconds))
            {
                if (session.StopBeforeCommand)
                {
                    await FinishStartupOnUiAsync(session, "已停止", commandId, commandId: commandId);
                    return;
                }
                FailureLog.Write("dispatch.agent-online-timeout", correlation: commandId, code: AgentOnlineTimeoutSeconds);
                AppendLog($"[通道：{tag}] ✗ 失败：连接通道后 {AgentOnlineTimeoutSeconds} 秒内仍未等到代理上线，本轮不下发任务。");
                AppendLog($"[通道：{tag}] 排查：① 目标账户是否真的登录了（会话列表里能看到它吗）；"
                    + "② 登录自启任务是否在（任务计划程序里的 YomoriAgent_…）；"
                    + "③ 改过 RDP 密码的话，重新保存凭据以刷新代理密钥。");

                // 账户本来就登录着时，登录自启任务不会重跑，代理也就不会出现 ——
                // 唯一正解是"注销目标账户 → 重新连接"，把这条可操作的路直接摆出来。
                if (isLocal)
                {
                    _ = PromptLogoffAndReconnectAsync(user);
                }

                await FinishStartupOnUiAsync(session, $"{AgentOnlineTimeoutSeconds} 秒内代理未连接", commandId, commandId: commandId);
                return;
            }

            AppendLog($"[通道：{tag}] 代理已连接，继续下发指令。");
            preConnected = true;
        }

        if (session.StopBeforeCommand)
        {
            await FinishStartupOnUiAsync(session, "已停止", commandId, commandId: commandId);
            return;
        }

        var calendarGeneration = calendar is not null && gateway is AgentSessionGateway calendarGateway
            ? calendarGateway.Server.CurrentGeneration : null;
        if (calendar is not null && calendarGeneration is null)
        {
            await FinishStartupOnUiAsync(session, "未获得有效代理会话", commandId, commandId: commandId);
            return;
        }

        // 代理已确认在线后再核验其真实握手版本：避免冷启动时因尚未连接而被当作“未知”放行，
        // 也避免使用重连前的旧状态缓存。
        if (orderedEnabled.Any(t => !TaskKinds.IsScript(t.TaskKind))
            && !EnsureAgentSupportsTypedTasks(gateway, tag))
        {
            FailureLog.Write("dispatch.agent-typed-tasks-unsupported", correlation: commandId);
            await FinishStartupOnUiAsync(session, "代理版本过旧", commandId, commandId: commandId);
            return;
        }

        // Snapshot once before the asynchronous capability probe: controller evidence and agent guards
        // must describe exactly the same immutable queue, including repeated scripts.
        foreach (var t in orderedEnabled.Where(t => t.PreviewStallEnabled && t.PreviewStallForceStop &&
            t.PreviewStallSeconds is < 60 or > 3600))
            AppendLog($"[通道：{tag}]「{t.DisplayName}」的卡死阈值无效。本次仅提醒，请将时间设为 60–3600 秒。");
        var stallTasks = FreezeStallTasks(orderedEnabled);
        var guards = stallTasks.Select((t, i) => (t, i)).Where(p => p.t.Auto)
            .Select(p => new TaskStallGuard(p.i + 1, p.t.Seconds)).ToList();
        string? stallGeneration = null;
        if (guards.Count > 0)
        {
            if (gateway is AgentSessionGateway sg && sg.Server.CurrentGeneration is { } g &&
                (calendarGeneration is null || calendarGeneration == g) && await sg.Server.ProbeTaskStallAsync(g))
                stallGeneration = g;
            else { guards.Clear(); AppendLog($"[通道：{tag}] 任务卡死检测本次仅提醒，请更新通道代理并重新连接。"); }
        }
        List<TaskConfig> commandTasks;
        try
        {
            commandTasks = snapshot;
            // Preview observation is controller-only. Do not put the feature into the wire config.
            foreach (var task in commandTasks)
            {
                task.PreviewStallEnabled = false;
                task.PreviewStallForceStop = false;
                task.PreviewStallSeconds = null;
                task.DailyPlanId = null;
            }
        }
        catch (Exception ex)
        {
            FailureLog.Write("dispatch.clone-task-configuration", ex, commandId);
            AppendLog($"[通道：{tag}] ✗ 任务配置准备失败，未下发指令：{ex.GetType().Name}: {ex.Message}");
            await FinishStartupOnUiAsync(session, "任务配置准备失败", commandId, commandId: commandId);
            return;
        }

        if (orderedEnabled.Any(t => t.IsScriptTask && t.UsesOkWindowMonitor) &&
            (gateway is not AgentSessionGateway windowGateway || windowGateway.Server.Implementation != "rust" ||
             !AgentVersionInfo.IsAtLeast(windowGateway.Server.AgentVersion, "3.2.7")))
        {
            const string message = "OK 系列的窗口完成判断需要 Rust 会话代理 3.2.7 或更新版本。请重新部署代理后重新登录目标账户。";
            FailureLog.Write("dispatch.agent-window-monitor-unsupported", correlation: commandId);
            AppendLog($"[通道：{tag}] {message}");
            _ = DialogHelper.ShowMessageAsync("请更新会话代理", $"通道「{tag}」{message}");
            await FinishStartupOnUiAsync(session, "代理版本过旧", commandId, commandId: commandId);
            return;
        }

        var enableLogErrorScreenshot = Config.EnableLogErrorScreenshot && commandTasks.Any(t => t.ExternalLogActive);
        var useModelForScreenshots = UseModelForLogErrorScreenshots;
        var logErrorScreenshot = enableLogErrorScreenshot && !useModelForScreenshots;
        var modelLogErrorScreenshot = enableLogErrorScreenshot && useModelForScreenshots;
        if (modelLogErrorScreenshot)
        {
            if (gateway is not AgentSessionGateway modelGateway || !modelGateway.Server.SupportsModelLogErrorCapture)
            {
                // 旧代理无法接受主控的 CaptureLogError 请求，回退到代理自身的原始规则截图；
                // 不能因为模型设置同时打开就把两个截图开关都关掉。
                AppendLog($"[通道：{tag}] 模型报错截图需要 Rust 会话代理 {AgentSessionServer.MinimumModelLogErrorCaptureVersion} 或更新版本，本轮回退为原始日志规则截图；请更新代理后重新登录目标账户。");
                modelLogErrorScreenshot = false;
                logErrorScreenshot = true;
            }
            else if (!TaskLogModel.Enabled)
                AppendLog($"[通道：{tag}] GPU 日志模型当前不可用，日志摘要与模型异常详情暂不可用；原始日志规则仍会触发报错截图。");
        }
        if (commandTasks.Any(t => t.UsesScriptExitCleanup) &&
            (gateway is not AgentSessionGateway gameExitGateway || gameExitGateway.Server.Implementation != "rust" ||
             !AgentVersionInfo.IsAtLeast(gameExitGateway.Server.AgentVersion, "3.2.3")))
        {
            AppendLog($"[通道：{tag}] 脚本退出后关闭游戏需要 Rust 会话代理 3.2.3 或更新版本，请重新部署代理后重新登录目标账户。");
            foreach (var task in commandTasks) task.CloseGameOnScriptExit = false;
        }
        if (logErrorScreenshot && (gateway is not AgentSessionGateway agentGateway ||
            agentGateway.Server.Implementation != "rust" ||
            !AgentVersionInfo.IsAtLeast(agentGateway.Server.AgentVersion, "3.2.1")))
        {
            AppendLog($"[通道：{tag}] 日志报错截图需要 Rust 会话代理 3.2.1 或更新版本，请重新部署代理后重新登录目标账户。");
            logErrorScreenshot = false;
        }

        if (logErrorScreenshot && gateway is AgentSessionGateway shotGateway &&
            !AgentVersionInfo.IsAtLeast(shotGateway.Server.AgentVersion, "3.2.5") &&
            AgentVersionInfo.IsAtLeast(shotGateway.Server.AgentVersion, "3.2.4"))
        {
            AppendLog($"[通道：{tag}] 请更新 Rust 会话代理并重新登录，恢复原有日志报错截图。");
        }

        var command = new RdpCommand
        {
            Id = commandId,
            Tasks = commandTasks,
            StallGuards = guards.Count > 0 ? guards : null,
            ShutdownAfterDone = Config.ShutdownAfterDone,
            ShutdownDelaySeconds = Config.ShutdownDelaySeconds,
            EnableTimeoutScreenshot = Config.EnableTimeoutScreenshot,
            EnableLogErrorScreenshot = logErrorScreenshot,
            EnableModelLogErrorScreenshot = modelLogErrorScreenshot,
            PreWaitDoneForOrder = preWaitOrder,
            // 通知一律由主控端发（见下面的 ApplyChannelTick / ReportSessionCompletion）。
            // 这两个键现在只用来让"目标账户里仍部署着的旧版代理"闭嘴 —— 它的通知在主控端
            // 看不到，纯属噪音。所以这里**固定发 false**，不跟随设置开关。
            NotifyOnTaskDone = false,
            NotifyOnAllDone = false,
        };

        gateway.EnsureDirectory();
        var trackingCommand = false;
        try
        {
            if (!ReferenceEquals(batch, _runBatch) || !batch.IsPending(session)) return;
            var dispatchIssue = calendar is null
                ? null
                : CalendarLaunchIssue(session, calendar, requireOnline: true);
            if (dispatchIssue is null && calendar is not null && !calendar.TryBindCommand(commandId))
                dispatchIssue = "日历指令归属已变化";
            if (dispatchIssue is not null)
            {
                await FinishStartupOnUiAsync(session, dispatchIssue, commandId, commandId: commandId);
                return;
            }
            if (session.StopBeforeCommand) { await FinishStartupOnUiAsync(session, "已停止", commandId, commandId: commandId); return; }
            if (batch.TakeWriteDirective(session, command.Id) is not { Kind: RunDirectiveKind.WriteCommand })
            {
                await FinishStartupOnUiAsync(session, session.StopBeforeCommand ? "已停止" : "通道启动授权失败，未下发",
                    commandId, commandId: commandId);
                return;
            }
            ObserveDispatchFact(session, DispatchFactKind.WriteStarted, commandId: command.Id);
            // 观察器跨 UI 队列时，用户或日历可能已撤销当前工作。实际传输前再核对，且不重新取得授权。
            if (!ReferenceEquals(batch, _runBatch) || !batch.IsPending(session)) return;
            var lateIssue = calendar is null ? null : CalendarLaunchIssue(session, calendar, requireOnline: true);
            if (session.StopBeforeCommand || lateIssue is not null)
            {
                await FinishStartupOnUiAsync(session, session.StopBeforeCommand ? "已停止" : lateIssue!,
                    commandId, commandId: commandId);
                return;
            }
            if (calendar is not null) calendar.MayHaveSent = true; // exception/unknown result: do not resend
            // null 表示网关未正常返回。只观察一次写入失败，原异常交给 RunChannelAsync 记录。
            var blockedAtTransport = false;
            var transportWritten = false;
            bool TransportStillOwned()
            {
                var owned = ReferenceEquals(batch, _runBatch) && batch.IsPending(session) &&
                    !session.StopBeforeCommand && !session.CompletionReported &&
                    (calendar is null || (CalendarSessionOwnedBy(session, calendar, batch.Id) &&
                        calendar.CommandId == command.Id));
                blockedAtTransport = !owned;
                return owned;
            }
            var sent = RunHostActions.AttemptCommandWrite(
                () => session.TryWriteCommand(command.Id, onTransportWritten =>
                    (calendarGeneration ?? stallGeneration) is { } dispatchGeneration
                        ? ((AgentSessionGateway)gateway).WriteConditionalCommand(command, dispatchGeneration, onTransportWritten)
                        : gateway.WriteCommand(command, onTransportWritten), out transportWritten, TransportStillOwned),
                receipt => ObserveDispatchFact(session, DispatchFactKind.WriteFailed, mayHaveBeenWritten: true,
                    failureStage: transportWritten ? "gateway-post-transport-setup" :
                        receipt is null ? "gateway-write-exception" : "gateway-write", commandId: command.Id));
            if (!RunHostActions.ShouldAwaitCommandReceipt(sent, transportWritten))
            {
                await RunOnUiThreadAsync(() =>
                {
                    if (calendar is not null &&
                        _runBatch.IsPending(session) &&
                        CalendarSessionOwnedBy(session, calendar, _runBatch.Id) &&
                        string.Equals(calendar.CommandId, commandId, StringComparison.Ordinal))
                    {
                        calendar.SendFailed = true;
                        calendar.MayHaveSent = false;
                    }
                }, commandId, "calendar-send-failed");
                if (blockedAtTransport)
                {
                    if (ReferenceEquals(batch, _runBatch) && batch.IsPending(session))
                        await FinishStartupOnUiAsync(session, session.StopBeforeCommand ? "已停止" : "通道启动失败",
                            commandId, commandId: commandId);
                    return;
                }
                FailureLog.Write("dispatch.gateway-write-failed", correlation: commandId);
                AppendLog($"[通道：{tag}] ✗ 指令下发失败：{gateway.LastError}");
                _ = DialogHelper.ShowMessageAsync("下发失败",
                    $"通道「{tag}」无法把指令送到代理（{gateway.CommandPath}）。\n\n" +
                    "请确认目标会话的代理在线；若改过密码，请重新保存凭据以刷新代理密钥。");

                // 这条通道不再等结果：标记收尾，让整轮计数能正常归零
                await FinishStartupOnUiAsync(session, "指令下发失败", commandId, commandId: commandId);
                return;
            }

            if (!sent)
            {
                // 传输已有真实确认，但本地主控准备失败。不得按未发结算或重发相同任务。
                FailureLog.Write("dispatch.gateway-post-transport-setup-failed", correlation: commandId,
                    level: FailureLog.Level.Warning, localOnly: true);
                AppendLog($"[通道：{tag}] 指令已写出，但主控准备阶段失败（诊断编号 {commandId}）。继续等待代理回执与状态，不重发。");
            }

            // 等代理回 ack：明确拒收要停止本条派发，缺能力、超时和读取错误只记为未知，
            // 继续沿用原状态轮询，不把未知伪装成已接收。
            var acceptance = await ConfirmCommandAcceptedAsync(gateway, tag, command.Id);
            if (acceptance.Result == CommandAcceptance.Rejected)
            {
                ObserveDispatchFact(session, DispatchFactKind.Rejected, failureStage: "ack-rejected", commandId: command.Id);
                await RunOnUiThreadAsync(() =>
                {
                    if (calendar is not null &&
                        _runBatch.IsPending(session) &&
                        CalendarSessionOwnedBy(session, calendar, _runBatch.Id) &&
                        string.Equals(calendar.CommandId, commandId, StringComparison.Ordinal))
                    {
                        calendar.Rejected = true;
                        calendar.MayHaveSent = false;
                    }
                }, commandId, "calendar-ack-rejected");
                await FinishStartupOnUiAsync(session, "代理拒收本批指令", commandId, commandId: commandId);
                return;
            }
            if (acceptance.Result == CommandAcceptance.Accepted)
                ObserveDispatchFact(session, DispatchFactKind.Acknowledged, commandId: command.Id);
            else
                ObserveDispatchFact(session, DispatchFactKind.TimedOut, mayHaveBeenWritten: true,
                    failureStage: acceptance.FailureStage, commandId: command.Id);

            // 先在 UI 线程核对批次归属，再在共享网关锁内确认本次会话仍是实际写出的所有者。
            // 会话替换后迟到的回执不能复位新会话的网关状态。
            await RunOnUiThreadAsync(() =>
            {
                if (!_runBatch.IsPending(session)) return;
                if (calendar is not null &&
                    (!CalendarSessionOwnedBy(session, calendar, _runBatch.Id) ||
                     !string.Equals(calendar.CommandId, commandId, StringComparison.Ordinal)))
                {
                    FailureLog.Write("dispatch.calendar-stale-owner", correlation: commandId,
                        level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                    return;
                }
                try
                {
                    if (!session.ResetStatusIfOwned(command.Id))
                    {
                        FailureLog.Write("dispatch.reset-gateway-stale-owner", correlation: commandId,
                            level: FailureLog.Level.Warning);
                        return;
                    }
                }
                catch (Exception error) { FailureLog.Write("dispatch.reset-gateway-status", error, commandId); }
                session.Begin(command.Id, tasks.Count, DateTimeOffset.Now, command.EnableModelLogErrorScreenshot);
                TrackStallPreview(session, command.Id, stallTasks, stallGeneration);
                trackingCommand = true;
            }, commandId, "track-dispatched-command");
        }
        finally
        {
            if (!trackingCommand)
            {
                try { gateway.EndLogAnalysis(command.Id); }
                catch (Exception error) { FailureLog.Write("dispatch.end-log-analysis", error, commandId); }
            }
        }
        if (!trackingCommand) return;
        if (session.StopBeforeCommand)
        {
            session.StopBeforeCommand = false;
            RequestScopeStop(session);
            MirrorSessionIfActive(session);
            return;
        }
        if (policy != ChannelLaunchPolicy.Normal)
        {
            session.SetStatusText("指令已写出，等待代理回执或任务进度…");
            MirrorSessionIfActive(session);
            AppendChannelLog(session, "编排指令已送出，等待本轮回执或任务进度；不再新建画面连接。");
            return;
        }

        session.SetStatusText("正在连接目标会话…");
        MirrorSessionIfActive(session);

        AppendLog($"[通道：{tag}] 已下发远程执行指令 {command.Id}，共 {tasks.Count} 个任务，目标：{host} / {user}。");

        // 目标账户已经登录着就不再新建连接（仅 mstsc 模式）。
        // Windows 客户端版同时只允许一个交互式会话，重复连接会把目标账户
        // 正在用的那个桌面接管过来（当前桌面则被踢到锁屏），
        // 而这对"把任务跑起来"毫无帮助 —— 代理直接在那个已有会话里跑就行。
        // 内嵌模式例外：画面要嵌进窗口就必须真正建立连接（重连会接回同一会话，无副作用）。
        RdpSessionInfo? reusableSession = null;
        var hasReusableSession = !IsEmbeddedMode && !UsesMstscaxMode
            && isLocal
            && RdpSessionService.TryGetReusableSession(user, out reusableSession);

        // M6：内嵌画面按通道分家 —— 每条通道各有各的 client，不再限制"只有第一条能内嵌"。
        // 已连上的通道直接复用，未连的才新建（原生侧上限 YCN_MAX_SESSIONS = 8，与并发上限一致）。
        var usesEmbedded = IsEmbeddedMode && !HasSurface(channel.Id);
        var reuseEmbedded = IsEmbeddedMode && HasSurface(channel.Id);
        // 开跑前已经连过（代理都上线了）就别再连一次：mstscax 模式下重复 StartMstscaxChannel
        // 会重建连接，画面会闪一下；mstsc 模式还会多开一个窗口。
        var usesMstscax = UsesMstscaxMode && !preConnected;

        if (reuseEmbedded)
        {
            AppendChannelLog(session, "内嵌画面已连接，直接复用（该通道的画面在它自己的通道页上）。");
        }
        else if (hasReusableSession)
        {
            AppendLog(
                $"[{tag}] 检测到账户「{user}」已经登录（会话 {reusableSession!.Id}，{reusableSession.StateText}），" +
                "直接复用它，本次不再新建远程桌面连接。");
        }
        else if (usesEmbedded)
        {
            // 内嵌模式：FreeRDP 连接，画面嵌入窗口；会话建立后代理照常接管（桥/心跳零改动）
            if (!TryStartEmbeddedConnect(channel.Id, host, user, channel.DesktopWidth, channel.DesktopHeight, out var embedMessage))
            {
                FailureLog.Write("dispatch.embedded-connect-failed", correlation: commandId);
                _ = DialogHelper.ShowMessageAsync("连接失败", embedMessage);
                session.SetStatusText("指令已下发，内嵌画面连接失败");
                MirrorSessionIfActive(session);
                return;
            }

            AppendChannelLog(session, "内嵌模式下任务画面显示在该通道页里；也可以随时点全屏接管键盘操作。");
            AppendChannelLog(session, "提示：任务跑在目标会话里，断开内嵌连接等于「断开连接」——会话与进程保留，任务继续跑。");
        }
        else if (usesMstscax)
        {
            if (!StartMstscaxChannel(channel.Id, App.MainWindow?.NativeHandle ?? IntPtr.Zero, _mstscaxConnectWidth, _mstscaxConnectHeight, out var mstscaxMessage))
            {
                FailureLog.Write("dispatch.mstscax-connect-failed", correlation: commandId);
                _ = DialogHelper.ShowMessageAsync("mstscax 连接失败", mstscaxMessage);
                session.SetStatusText("指令已下发，mstscax 画面连接失败");
                MirrorSessionIfActive(session);
                return;
            }
            AppendChannelLog(session, GetMstscaxSurface(channel.Id)?.IsLoginComplete == true
                ? "复用已登录的 mstscax 会话。"
                : "等待 mstscax 远程登录完成。");
        }
        else if (!preConnected)
        {
            // 用系统自带的远程桌面（mstsc）打开独立窗口。
            // .rdp 文件名带通道 id —— 否则两条通道会互相覆盖同一份会话文件。
            var started = StartChannelMstsc(channel, host, out var connectMessage);

            if (!started)
            {
                FailureLog.Write("dispatch.mstsc-connect-failed", correlation: commandId);
                _ = DialogHelper.ShowMessageAsync("连接失败", connectMessage);
                session.SetStatusText("指令已下发，远程桌面窗口启动失败");
                MirrorSessionIfActive(session);
                return;
            }

            AppendLog($"[通道：{tag}] {connectMessage}");
            if (isLocal)
            {
                AppendLog($"[通道：{tag}] 提示：Windows 客户端版同时只允许一个交互式会话，连接后当前桌面会被锁定，任务在目标账户中执行。");
                AppendLog($"[通道：{tag}] 任务跑在目标会话里：关闭远程桌面窗口时请选「断开连接」（会话和进程会保留，任务继续跑），不要选「注销」—— 注销会销毁会话，代理与脚本会被系统一并终止。");
            }
            else
            {
                AppendLog($"[通道：{tag}] 提示：远程目标需要一个双方都能读写的共享目录来传递指令与进度，Agent 会在对方机器上自动接管任务。");
            }
        }
        else
        {
            // 开跑前已经连过、代理也确认在线了：本轮直接复用，不再重复建连。
            AppendChannelLog(session, "通道已连接、代理已上线（开跑前已确认），本轮直接复用。");
        }

        if (gateway is not AgentSessionGateway)
        {
            if (!_runBatch.IsPending(session) || session.CommandId != commandId) return;
            IsRdpBusy = true;
            MirrorSessionIfActive(session);
            await WaitForChannelReadyAsync(session, isLocal, hasReusableSession, reusableSession);
        }

        await RunOnUiThreadAsync(() =>
        {
            if (!_runBatch.IsPending(session) || session.CommandId != commandId) return;
            if (gateway is AgentSessionGateway) IsRdpBusy = false;
            RefreshRdpReadiness();
        }, commandId, "publish-channel-connection-result");
    }

    /// <summary>
    /// 等某条通道的代理连上（点「开始执行」后的默认路径）。
    ///
    /// <para>判据只用会话层探针 <see cref="_agentSessions"/>.IsOnline —— 与开跑前那道
    /// 旧闸门同一个信号源，只是从"立即判死"改成"给 45 秒"。桥里的 status.json 在
    /// TCP 迁移后不再更新，绝不能拿它当判据（会把在线的代理判成离线）。</para>
    /// </summary>
    /// <returns>true = 已连上；false = 超时或用户点了停止。</returns>
    private async Task<bool> WaitForAgentOnlineAsync(RdpChannelSession session, RdpChannel channel, string tag, int seconds, Func<bool>? stillCurrent = null)
    {
        return await RunHostActions.WaitForAgentOnlineAsync(tag, seconds,
            () => _agentSessions.IsOnline(channel), () => session.StopBeforeCommand, stillCurrent, AppendLog);
    }

    /// <summary>
    /// 等这条通道"可执行"：本机目标先等会话建立，再等目标会话里的代理上线；
    /// 远程目标等不到（会话不在本机），交给 status.json 轮询反映真实进度。
    /// </summary>
    private async Task WaitForChannelReadyAsync(
        RdpChannelSession session, bool isLocal, bool hasReusableSession, RdpSessionInfo? reusableSession)
    {
        var tag = session.DisplayName;
        var user = session.TargetUser;
        var channel = session.Channel!;

        if (!isLocal)
        {
            IsRdpBusy = false;
            session.SetStatusText($"已连接 {channel.Host}，等待对方会话代理接管…");
            MirrorSessionIfActive(session);
            AppendLog($"[通道：{tag}] 远程目标无法在本机枚举会话，以下方回传的 status.json 为准；若长时间无进展，请检查对方是否已部署会话代理并指向同一共享目录。");
            return;
        }

        var timeout = RdpSettings.ConnectTimeoutSeconds;

        // 本机目标：先等目标会话真的建立起来（WTS 能枚举到）
        var connected = await Task.Run(() => RdpSessionService.WaitForSession(
            user,
            timeout,
            CancellationToken.None));

        if (!connected)
        {
            IsRdpBusy = false;
            session.SetStatusText("等待目标会话超时");
            MirrorSessionIfActive(session);
            AppendLog($"[通道：{tag}] 等待目标会话超时（{timeout} 秒）。请确认凭据正确、目标账户允许远程登录，或手动在远程桌面窗口里完成登录。");
            return;
        }

        var created = reusableSession ?? RdpSessionService.FindSession(user);
        session.SetStatusText($"目标会话已就绪（会话 {created?.Id}），正在等待会话代理上线…");
        MirrorSessionIfActive(session);
        AppendLog(hasReusableSession
            ? $"[{tag}] 复用已有会话 {created?.Id}，无需等待登录。"
            : $"[{tag}] 目标账户会话已建立。");
        AppendLog($"[通道：{tag}] 会话代理会随目标账户登录自动启动并常驻等待指令，正在确认它是否在线…");

        // 【不再隔空拉起】代理随登录自启且常驻，主控端只负责确认它上线。
        // 复用已有会话这一路同样要确认 —— 账户本来就登录着，启动项不会重跑，代理很可能不在线。
        var online = await Task.Run(() => RdpSessionService.WaitForAgentOnline(
            user,
            channel.BridgePath,
            timeout,
            CancellationToken.None,
            channel.Id));

        IsRdpBusy = false;

        if (online)
        {
            session.SetStatusText("会话代理已上线，等待接管任务…");
            MirrorSessionIfActive(session);
            AppendLog($"[通道：{tag}] 已确认会话代理在线，任务将自动交接给它。");
            return;
        }

        session.SetStatusText("目标账户已登录，但会话代理没有上线");
        MirrorSessionIfActive(session);
        AppendLog($"[通道：{tag}] 等待会话代理上线超时（{timeout} 秒）：目标账户虽然在会话里，但代理没有随之启动。");
        AppendLog($"[通道：{tag}] 原因：代理只在目标账户「登录」那一刻由启动项拉起；账户本来就登录着时，启动项不会重跑，代理也就不在。");
        _ = PromptLogoffAndReconnectAsync(user);
    }
    /// <summary>
    /// 代理没上线时的可操作引导：把「注销目标账户 → 重新连接」这条正解摆到用户面前。
    ///
    /// 为什么必须注销后重连：代理只在目标账户登录那一刻由公共启动目录的快捷方式拉起。
    /// 账户本来就登录着时，启动项不会重跑，任何"隔空拉起"的旁路都已经删除，
    /// 唯一能让代理起来的方式就是让账户重新登录一次。
    /// 注销直接复用现有的 WTS 注销能力（<see cref="RdpSessionService.LogoffSession"/>）。
    /// </summary>
    /// <param name="targetUser">出问题的通道的目标账户；不传则用设置页当前配置的账户。</param>
    private async Task PromptLogoffAndReconnectAsync(string? targetUser = null)
    {
        try
        {
            var result = await DialogHelper.ShowMessageAsync(
                "目标账户已登录，但会话代理没有上线",
                "目标账户已登录，但会话代理没有上线。\n\n" +
                "请用「注销目标账户」后重新连接一次 —— 登录时启动项会自动拉起代理。\n\n" +
                "原因：代理只在目标账户「登录」那一刻由启动项拉起；账户本来就登录着时，启动项不会重跑，代理也就不在。",
                closeText: "稍后再说",
                primaryText: "注销目标账户");

            if (result != Microsoft.UI.Xaml.Controls.ContentDialogResult.Primary)
            {
                AppendLog("已选择稍后处理；代理上线前任务不会被接管。");
                return;
            }

            var session = RdpSessionService.FindSession(targetUser ?? RdpSettings.TargetUser);
            if (session is null)
            {
                AppendLog("注销目标账户失败：找不到目标账户的会话，可能已经断开或注销。");
                return;
            }

            if (RdpSessionService.LogoffSession(session.Id, out var message))
            {
                AppendLog($"{message}请重新点击「连接并执行」——目标账户登录时启动项会自动拉起代理。");
            }
            else
            {
                AppendLog(message);
            }

            RefreshRdpReadiness();
        }
        catch (Exception ex)
        {
            FailureLog.Write("rdp-session.reconnect-prompt", ex, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            AppendLog($"注销引导对话框失败：{ex.Message}");
        }
    }

    // ---------------- 状态轮询 ----------------

    private void StartRdpPolling()
    {
        if (_rdpPollTimer is not null) return;
        var timer = _dispatcher.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1);
        timer.Tick += (sender, _) => { if (ReferenceEquals(_rdpPollTimer, sender)) PollRdpStatus(); };
        timer.Start();
        _rdpPollTimer = timer;
    }

    private void StopRdpPolling()
    {
        var timer = _rdpPollTimer;
        _rdpPollTimer = null;
        timer?.Stop();
        foreach (var run in _previewStalls.Values) run.Interrupt();
        _previewStalls.Clear();
    }

    /// <summary>
    /// 每秒遍历**全部通道**的桥。每条通道各自校验指令归属、各自判定完成 ——
    /// 这正是多通道并行与改造前"全局单例轮询"的根本差别。
    /// </summary>
    private bool _rdpPollBusy;

    private async void PollRdpStatus()
    {
        if (_sessions.Count == 0)
        {
            return;
        }

        if (_rdpPollBusy) return;
        _rdpPollBusy = true;
        try
        {
            foreach (var session in _sessions.ToList())
            {
                if (!session.IsRemote || session.CommandId is not { } commandId) continue;
                try { await PollChannelAsync(session, commandId); }
                catch (Exception error)
                {
                    FailureLog.Write("dispatch.apply-channel-poll", error, commandId);
                }
            }
            await RunOnUiThreadAsync(() => { if (_activeSession is not null) MirrorActiveSession(); });
        }
        catch (Exception ex)
        {
            FailureLog.Write("dispatch.poll-status", ex);
        }
        finally { _rdpPollBusy = false; }
    }

    private async Task PollChannelAsync(RdpChannelSession session, string commandId)
    {
        try { ServiceStopRequest(session, DateTimeOffset.Now); }
        catch (Exception error) { FailureLog.Write("dispatch.resend-stop", error, commandId); }

        var offset = session.LiveLogByteOffset;
        var channel = RdpChannelPaths.Slug(session.Channel?.User);
        var captureModelErrors = session.CaptureModelErrors;
        var snapshot = await Task.Run(() =>
        {
            var result = session.ReadPollSnapshot(commandId, offset,
                (operation, error) => FailureLog.Write(operation, error, commandId));
            // TCP 代理由主控按通道归档日志。单条归档失败不应拦住状态帧和接下来的日志。
            foreach (var log in result.Logs)
            {
                try { ArchiveChannelLog(channel, commandId, log, captureModelErrors); }
                catch (Exception error) { FailureLog.Write("dispatch.archive-live-log", error, commandId); }
            }
            return result;
        });
        await RunOnUiThreadAsync(() =>
        {
            if (!_sessions.Contains(session) || session.CommandId != commandId) return;
            if (snapshot.LogsRead)
            {
                try { session.ApplyLiveLogs(commandId, snapshot.Offset, snapshot.Logs); }
                catch (Exception error) { FailureLog.Write("dispatch.apply-live-logs", error, commandId); }
            }
            var now = DateTimeOffset.Now;
            var timeout = RdpSettings.ConnectTimeoutSeconds;
            if (session.ObserveStatusGap(snapshot.Status, now, timeout) is { } observation)
            {
                if (!observation.Recovered)
                    ObserveDispatchFact(session, DispatchFactKind.TimedOut, mayHaveBeenWritten: true,
                        failureStage: observation.Operation);
                FailureLog.Write(observation.Operation, correlation: commandId, elapsedMs: observation.ElapsedMs,
                    level: observation.Recovered ? FailureLog.Level.Info : FailureLog.Level.Warning);
            }
            if (snapshot.Status is { } status)
            {
                var tick = session.Tick(status, now, timeout);
                try
                {
                    ApplyChannelTick(session, tick);
                    UpdateStallPreview(session, tick);
                }
                finally { if (tick.CompletionSignaled) ReportSessionCompletion(session, tick); }
            }
            else
            {
                UpdateStallPreview(session, null);
            }
        });
    }

    private static void ArchiveChannelLog(string channel, string commandId, RdpLiveLog log, bool captureModelErrors)
    {
        var level = (log.Level ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "trc" or "trace" => ExternalLogLevel.Trace,
            "dbg" or "debug" => ExternalLogLevel.Debug,
            "wrn" or "warn" => ExternalLogLevel.Warn,
            "err" or "error" => ExternalLogLevel.Error,
            _ => ExternalLogLevel.Unknown,
        };
        if (!ExternalLogFilter.ShouldArchive(level)) return;
        var text = log.ArchiveMessage ?? log.Message ?? string.Empty;
        if (text.Length == 0 && log.AnalysisErrors.Count == 0) return;
        var time = TaskLogFindings.LogTime(DateTime.Now,
            log.AnalysisErrors.FirstOrDefault()?.SourceTime is { Length: > 0 } errorTime ? errorTime : log.Time);
        var archivePath = ExternalLogStore.TodayFilePath(channel, time);
        var modelErrors = (TaskLogModel.ErrorsEnabled || captureModelErrors) &&
            TaskLogModel.IsCurrentAnalysis(log.AnalysisModelIdentity, log.AnalysisModelGeneration);
        // 规则捕获来自投影保留的 RawCaptureId（主控已清掉代理的 CaptureTail 触发令牌）。
        // 模型失败或模型判断“无异常”时，仍要用规则文本保留一条带捕获标识的 finding。
        IReadOnlyList<AnalyzedTaskError> analysisErrors = modelErrors || string.IsNullOrEmpty(log.AnalysisModelIdentity)
            ? log.AnalysisErrors : Array.Empty<AnalyzedTaskError>();
        var findings = BuildCaptureFindings(analysisErrors, time, log.TaskName, log.RawCaptureId ?? string.Empty,
            commandId, modelErrors, text.Length > 0 ? text : "日志报错");
        TaskLogFindings.Append(archivePath, $"[{time:HH:mm:ss}] [{log.TaskName}] {text}",
            modelErrors && log.AnalysisComplete, findings, log.AnalysisModelIdentity);
    }

    /// <summary>
    /// 生成本轮归档里的 finding。模型只负责摘要：有可用的模型/规则分析时沿用
    /// <see cref="TaskLogFindings.FromAnalysis"/>；只要存在原始规则捕获标识，就必须留下
    /// 一条带该标识的 finding，模型失败、模型无结论或非模型模式都不能把它丢掉。
    /// </summary>
    private static IReadOnlyList<TaskLogFindings.Finding> BuildCaptureFindings(
        IReadOnlyList<AnalyzedTaskError> analysisErrors, DateTime time, string taskName,
        string captureId, string runId, bool includeAnalysis, string fallbackText)
    {
        if (analysisErrors.Count > 0 && (includeAnalysis || captureId.Length > 0))
            return TaskLogFindings.FromAnalysis(analysisErrors, time, taskName, captureId, runId);
        if (captureId.Length == 0) return Array.Empty<TaskLogFindings.Finding>();
        var ruleText = string.IsNullOrWhiteSpace(fallbackText) ? "日志报错" : fallbackText.Trim();
        return new[] { new TaskLogFindings.Finding(0, time, taskName, ruleText, captureId, runId) };
    }

    /// <summary>
    /// 本地执行路径下读到的外部脚本日志行。
    ///
    /// 做两件事，用途不同：
    ///   ① 落进 <c>external_logs/local/local-YYYY-MM-DD.log</c>（事后排障）；
    ///   ② 追加到「本地执行」组的独立实时日志列表（界面实时看）。
    ///
    /// TRACE/DEBUG 级不落盘也不上屏，理由见 <see cref="ExternalLogFilter.ShouldArchive"/>；
    /// 被省略的行按批补一条摘要，避免让人误以为脚本没输出。
    ///
    /// 不弹通知 —— 日志是高频流，一条一弹等于刷屏；通知只留给任务完成这类里程碑。
    /// </summary>
    private readonly ConcurrentQueue<(RdpChannelSession Session, TaskExternalLogLine Item)> _localLiveLogs = new();
    private readonly FailureLog.RepeatedStatus _localLiveLogOverflow = new("ui.local-live-log-overflow");
    private int _localLiveLogPostPending;

    /// <summary>本地执行路径下累计被省略的 TRACE/DEBUG 行数（见 <see cref="ExternalLogFilter.ShouldArchive"/>）。</summary>
    private int _omittedLocalLogLines;

    private const int OmittedLocalLogReportBatch = 500;

    private void OnExternalLogLine(RdpChannelSession? session, TaskExternalLogLine item)
    {
        if (session is null || (item.Line.ArchiveText.Length == 0 && item.Line.AnalysisErrors.Count == 0)) return;
        var archivePath = ExternalLogStore.TodayFilePath(ExternalLogStore.LocalChannelTag, DateTime.Now);

        if (!ExternalLogFilter.ShouldArchive(item.Line.Level))
        {
            var omitted = Interlocked.Increment(ref _omittedLocalLogLines);
            if (omitted % OmittedLocalLogReportBatch == 0)
            {
                ExternalLogStore.Append(
                    archivePath,
                    $"[{FormatHelper.NowTimeText()}] [已省略累计 {omitted} 行 TRACE/DEBUG 日志" +
                    "（外部日志只保留 INFO 及以上；需要明细请设 " +
                    ExternalLogFilter.VerboseEnvironmentVariable + "=1 后重启）]");
            }

            return;
        }

        // 归档写节点档；上屏用当前视图文本（为空说明这一行只在节点档里存在）。
        var text = ExternalLogText(item.Line.ArchiveText, item.Line.Level);
        var sourceTime = item.Line.AnalysisErrors.FirstOrDefault()?.SourceTime;
        var time = TaskLogFindings.LogTime(DateTime.Now, string.IsNullOrEmpty(sourceTime) ? item.Line.SourceTime : sourceTime);
        var modelErrors = (TaskLogModel.ErrorsEnabled || item.CaptureModelErrors) &&
            TaskLogModel.IsCurrentAnalysis(item.Line.AnalysisModelIdentity, item.Line.AnalysisModelGeneration);
        // 规则捕获标识来自 ExternalLogTail 的原始行基线，不再由 CaptureModelErrors 决定。
        // 模型失败、模型返回空结论或模型未启用时，都必须把规则截图挂到对应 finding。
        IReadOnlyList<AnalyzedTaskError> analysisErrors = modelErrors || string.IsNullOrEmpty(item.Line.AnalysisModelIdentity)
            ? item.Line.AnalysisErrors : Array.Empty<AnalyzedTaskError>();
        var findings = BuildCaptureFindings(analysisErrors, time, item.TaskName, item.Line.ErrorCaptureId, item.RunId,
            modelErrors, item.Line.ArchiveText.Length > 0 ? item.Line.ArchiveText : text);
        TaskLogFindings.Append(ExternalLogStore.TodayFilePath(ExternalLogStore.LocalChannelTag, time),
            $"[{time:HH:mm:ss}] [{item.TaskName}] {text}", modelErrors && item.Line.AnalysisComplete, findings, item.Line.AnalysisModelIdentity);
        if (item.Line.PanelText.Length == 0) return;
        _localLiveLogs.Enqueue((session, item));
        // The display queue is bounded independently from the archive.
        while (_localLiveLogs.Count > 4000 && _localLiveLogs.TryDequeue(out var omitted))
            _localLiveLogOverflow.Observe(4000, omitted.Item.RunId);
        ScheduleLocalLiveLogDrain(item.RunId);
    }

    private void ScheduleLocalLiveLogDrain(string? correlation, bool defer = false)
    {
        if (Interlocked.CompareExchange(ref _localLiveLogPostPending, 1, 0) != 0) return;
        var posted = false;
        try
        {
            posted = _uiDispatch.Post(DrainLocalLiveLogs, "drain-local-live-logs", correlation, alwaysEnqueue: defer);
        }
        finally
        {
            if (!posted) Volatile.Write(ref _localLiveLogPostPending, 0);
        }
    }

    private void DrainLocalLiveLogs()
    {
        try
        {
            for (var i = 0; i < 500 && _localLiveLogs.TryDequeue(out var entry); i++)
            {
                try
                {
                    var line = entry.Item.Line;
                    // 深度适配行自带 ✗ / ⚠ 符号，紧凑行直接显示。
                    var text = line.PanelCompact ? line.PanelText : ExternalLogText(line.PanelText, line.Level);
                    entry.Session.AddExternalLogLine(text, line.Level == ExternalLogLevel.Error,
                        line.Level.ToString().ToLowerInvariant(), entry.Item.TaskName,
                        line.PanelCompact, line.PanelKind.ToString(), line.SourceTime);
                }
                catch (Exception error) { FailureLog.Write("ui.display-local-live-log", error, entry.Item.RunId); }
            }
        }
        finally
        {
            Volatile.Write(ref _localLiveLogPostPending, 0);
            if (_localLiveLogs.TryPeek(out var next)) ScheduleLocalLiveLogDrain(next.Item.RunId, defer: true);
            else _localLiveLogOverflow.Observe(0);
        }
    }

    /// <summary>给日志文本加级别前缀（错误 / 警告），其余原样。</summary>
    private static string ExternalLogText(string text, ExternalLogLevel level) => level switch
    {
        ExternalLogLevel.Error => $"[错误] {text}",
        ExternalLogLevel.Warn => $"[警告] {text}",
        _ => text,
    };

    /// <summary>
    /// 把一次轮询结果落成用户可见的动作（日志 / 通知 / 收尾）。
    /// Session 只改状态、不产生副作用，副作用统一收在这里。
    /// </summary>
    private void ObserveDispatchFact(
        RdpChannelSession session,
        DispatchFactKind kind,
        long eventSequence = 0,
        DispatchExecutionResult result = DispatchExecutionResult.Unknown,
        bool mayHaveBeenWritten = false,
        string? failureStage = null,
        string? commandId = null)
    {
        if (!session.IsRemote) return;
        try
        {
            if (!_dispatcher.HasThreadAccess)
            {
                RunOnUiThreadSync(() => ObserveDispatchFactCore(session, kind, eventSequence, result,
                    mayHaveBeenWritten, failureStage, commandId), commandId ?? session.CommandId, "observe-dispatch-fact");
                return;
            }

            ObserveDispatchFactCore(session, kind, eventSequence, result, mayHaveBeenWritten, failureStage, commandId);
        }
        catch (Exception error)
        {
            // 观察失败不能遮蔽网关写入异常，也不能中断原有收尾。
            FailureLog.Write("dispatch.readonly-observation-ui", error, commandId ?? session.CommandId,
                level: FailureLog.Level.Warning, coalesce: true);
        }
    }

    private void ObserveDispatchFactCore(
        RdpChannelSession session,
        DispatchFactKind kind,
        long eventSequence,
        DispatchExecutionResult result,
        bool mayHaveBeenWritten,
        string? failureStage,
        string? commandId)
    {
        try
        {
            if (!_runBatch.IsPending(session)) return;
            var described = _runBatch.DescribeAttempt(session).Identity;
            // 未指定时沿用会话命令。显式空串表示本次尚未分配命令，不从快照补号。
            var identity = commandId is null ||
                string.Equals(described.CommandId, commandId, StringComparison.Ordinal)
                ? described
                : described with { CommandId = commandId };
            var previous = _runBatch.ObservedAttempt(session);
            var fact = new DispatchAttemptFact(
                kind, identity, eventSequence, result, mayHaveBeenWritten, failureStage);
            var decision = _runBatch.Observe(session, fact);
            _runObserver.Observe(session.InstanceId, previous, fact, decision);
            if (decision.Ignored && decision.IgnoreReason is not DispatchIgnoreReason.DuplicateEvent
                and not DispatchIgnoreReason.OutOfOrderEvent)
            {
                FailureLog.Write("dispatch.readonly-observation", correlation: identity.CommandId,
                    code: (int)decision.IgnoreReason,
                    observations: eventSequence is >= int.MinValue and <= int.MaxValue ? (int)eventSequence : null,
                    level: FailureLog.Level.Warning, coalesce: true);
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("dispatch.readonly-observation-failed", error, session.CommandId,
                level: FailureLog.Level.Warning, coalesce: true);
        }
    }

    private void ApplyChannelTick(RdpChannelSession session, RdpChannelTick tick)
    {
        var tag = session.DisplayName;

        // ① 归属不匹配：桥里还是上一轮指令的状态（或本指令尚未落地）→
        //    这是"等待代理接管"的正常过渡态，绝不报失联，也不采信它的进度与事件。
        if (tick.AwaitingAgent)
        {
            if (tick.AwaitingAgentFirstTime)
            {
                AppendLog($"[通道：{tag}] 等待目标会话中的代理接管（尚未收到本指令的心跳，属正常过渡）。");
            }

            if (tick.HeartbeatRecovered)
            {
                AppendLog($"[通道：{tag}] ✓ 会话代理心跳已恢复，任务继续运行。");
            }

            return;
        }

        // ② 事件
        foreach (var ev in tick.NewEvents)
        {
            // Finished 也是外部事实，只说明代理报告过结束，不在事件循环里结算。
            // 传 Unknown 让领域观察保持运行态，最终结果由 ReportSessionCompletion 统一决定。
            ObserveDispatchFact(session, DispatchFactKind.TaskEvent, ev.Seq,
                DispatchExecutionResult.Unknown, failureStage: ev.Result.Code);
            try { AppendLog($"[通道：{tag}] {ev.Time} {ev.Headline}"); }
            catch (Exception error) { FailureLog.Write("dispatch.log-task-event", error, session.CommandId); }

            // 通知只在这里（主控端）发：目标会话里弹的 Toast 在主控端桌面上看不到，
            // 所以代理侧已经完全不发通知了，全部由主控端轮询到事件后补发。
            //
            // 不做「窗口是否在前台」判断：Toast 由系统通知平台投递，与应用窗口焦点无关。
            // 真正会吞掉横幅的只有会话锁定、专注助手、系统设置里关掉本应用的横幅 ——
            // 这些都与焦点无关，按焦点拦截只会把「切到别的窗口」这种正常场景一起吞掉。
            if (ev.Kind == RdpEventKinds.TaskDone && RdpSettings.NotifyOnTaskDone)
            {
                try
                {
                    var title = NotificationService.TaskDoneTitle(ev.Index, ev.Total, ev.IsAbnormal);
                    var body = NotificationService.TaskDoneBody(ev.TaskName, ev.ElapsedSeconds);
                    if (ev.Result.Stage == "skipped")
                    {
                        title = $"任务已跳过（{ev.Index}/{ev.Total}）";
                        body = ev.Headline;
                    }
                    else if (ev.Result.Code is "preview_stall" or "preview_stall_cleanup_unconfirmed")
                        body = $"{ev.Headline}（耗时 {ev.ElapsedSeconds} 秒）";
                    if (!NotificationService.Show(title, body, session.CommandId, ev.Index))
                    {
                        FailureLog.Write("dispatch.task-notification-rejected", correlation: session.CommandId, code: ev.Index);
                        WarnNotificationOnce();
                    }
                }
                catch (Exception error) { FailureLog.Write("dispatch.task-notification", error, session.CommandId, code: ev.Index); }
            }
        }

        if (tick.Status?.Phase is "running" or "stopping")
            ObserveDispatchFact(session, DispatchFactKind.Progress);

        // 心跳恢复要补一条日志（否则日志会永远停在"断开连接"，用户翻日志只看到误报）
        if (tick.HeartbeatRecovered)
        {
            FailureLog.Write("dispatch.heartbeat-recovered", correlation: session.CommandId, level: FailureLog.Level.Info);
            AppendLog($"[通道：{tag}] ✓ 会话代理心跳已恢复，任务继续运行。");
        }

        // ③ 失联：只报一次，避免每秒刷屏
        if (tick.JustWentStale)
        {
            ObserveDispatchFact(session, DispatchFactKind.TimedOut, mayHaveBeenWritten: true,
                failureStage: "heartbeat-stale");
            FailureLog.Write("dispatch.heartbeat-stale", correlation: session.CommandId, code: RdpHeartbeat.TimeoutSeconds,
                level: FailureLog.Level.Warning);
            var summary =
                $"任务「{session.TaskDisplay}」停在 {session.Progress} / {session.Total}（已运行 {session.ElapsedText}）";

            session.MarkStale();

            AppendLog($"[通道：{tag}] ⚠ 已超过 {RdpHeartbeat.TimeoutSeconds} 秒没收到会话代理心跳。最后状态：{summary}。");
            AppendLog($"[通道：{tag}] 目标会话很可能已经断开或被注销 —— 会话里的代理与脚本进程会随之终止，所以进度不再更新。");
            AppendLog($"[通道：{tag}] 如果是你主动断开的远程桌面：请用「断开连接」而不是「注销目标账户」，任务才能在后台继续跑。");

            if (RdpSettings.NotifyOnChannelDone)
            {
                if (!NotificationService.ShowSummary($"Yomori：通道「{tag}」代理失联", $"最后状态：{summary}", session.CommandId))
                    WarnNotificationOnce();
            }
        }

        // ④ 完成由 PollChannelAsync finally 调用 ReportSessionCompletion 结算。
        // 事件序号已在上面的 TaskEvent 事实中消费，不能复用来伪造 Completed。
        if (tick.CompletionSignaled) return;

        // ⑤ 停止请求的回执：代理把相位切成 stopping，或回了"收到停止请求"的日志事件。
        //    拿到回执就不再重发，界面文案也跟着切成"正在收尾"。
        if (session.StopPending && !session.StopAcked && StopAckedBy(tick))
        {
            session.MarkStopAcked();
            ObserveDispatchFact(session, DispatchFactKind.StopAcknowledged, failureStage: "stop-acknowledged");
            AppendLog($"[通道：{tag}] 目标会话的代理已收到停止请求，正在收尾。");
        }

        // ⑥ 已请求停止但还没收尾：把文案固定住 ——
        //    否则下一拍就会被代理回传的"运行中"盖回去，用户以为点击没生效。
        if (session.StopPending)
        {
            session.SetStatusText(session.StopAcked
                ? "已请求停止，目标会话正在收尾…"
                : "已请求停止，等待目标会话确认…");
        }
    }

    /// <summary>
    /// 本拍是否表明目标代理已经收到停止请求。
    /// 相位 stopping 是代理的显式回执；日志事件是兜底（老一点的实现只写事件不改相位）。
    /// </summary>
    private static bool StopAckedBy(RdpChannelTick tick)
    {
        if (string.Equals(tick.Status?.Phase, "stopping", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var ev in tick.NewEvents)
        {
            if (ev.Message.Contains("收到停止请求") || ev.Message.Contains("收到紧急停止请求"))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 停止请求没回执就补发 —— 之前只写一次 stop.json，之后完全不管：
    /// 代理漏读（正卡在清理里）、或还是旧副本（不认识 stop.json）时，
    /// 用户点完「停止执行」就再也等不到任何反馈，只能干看着任务继续跑。
    /// </summary>
    private void ServiceStopRequest(RdpChannelSession session, DateTimeOffset now)
    {
        if (!session.NeedsStopResend(now))
        {
            return;
        }

        if (!session.WriteStop(session.StopEmergency, out var error, session.StopScriptOnly))
        {
            FailureLog.Write("dispatch.resend-stop-write-failed", correlation: session.CommandId, code: session.StopSendCount);
            AppendChannelLog(session, $"⚠ 重发停止请求失败：{error}");
            return;
        }

        session.MarkStopResent(now);
        var tag = session.DisplayName;
        var times = session.StopSendCount;

        if (session.StopGiveUp)
        {
            ObserveDispatchFact(session, DispatchFactKind.TimedOut, mayHaveBeenWritten: true,
                failureStage: "stop-ack-timeout");
            FailureLog.Write("dispatch.stop-ack-missing", correlation: session.CommandId, code: times);
            AppendLog($"[通道：{tag}] ⚠ 已下发 {times} 次停止请求，目标会话的代理始终没有回执。");
            AppendLog($"[通道：{tag}] 大概率是目标会话里跑的还是旧版本代理（不认识 stop.json）。");
            AppendLog($"[通道：{tag}] 请在设置页重新「部署会话代理」，然后注销目标账户再重新连接一次。");
            return;
        }

        AppendLog($"[通道：{tag}] 停止请求暂未收到目标代理的回执（第 {times} 次下发），继续等待。");
    }

    /// <summary>
    /// 一条通道的远程执行收尾 —— "跑完了"这件事的全部用户感知都在这。
    ///
    /// 幂等：一整轮指令只收尾一次（完成信号可能来自 Finished 事件，也可能来自终态相位，
    /// 两者可能同时命中，必须保证「汇总通知 / 结束日志 / 刷统计」只做一次）。
    /// 多通道下每条通道各自收尾，收尾完一条才减计数，全部减完才算整轮结束。
    /// </summary>
    /// <param name="session">收尾的通道。</param>
    /// <param name="tick">完成那一刻的轮询结果（用于取结束文案与异常标记）。</param>
    private void ReportSessionCompletion(RdpChannelSession session, RdpChannelTick tick)
    {
        if (!_runBatch.IsPending(session)) return;

        var commandId = session.CommandId;
        var correlation = commandId ?? _runBatch.Id;
        var completion = DispatchCompletion.Classify(session.StopRequested, tick.Status?.Phase, tick.Abnormal);
        ObserveDispatchFact(session, DispatchFactKind.Completed, result: completion,
            failureStage: completion == DispatchExecutionResult.Failed ? "agent-reported-abnormal" : null,
            commandId: commandId);
        var stopped = completion == DispatchExecutionResult.Stopped;
        var abnormal = tick.Abnormal && !stopped;
        var result = new RunPartResult(session.DisplayName, true, abnormal, "代理已报告结束，生成通道汇总时失败", null, stopped);
        try
        {
            if (abnormal) FailureLog.Write("dispatch.agent-reported-abnormal", correlation: correlation);
            result = BuildSessionCompletion(session, tick, stopped, abnormal);
        }
        catch (Exception error) { FailureLog.Write("dispatch.compose-channel-completion", error, correlation); }
        FinishRunPart(session, result, correlation, () =>
        {
            session.UpdateLocal(phase: stopped ? "stopped" : abnormal ? "error" : "done", statusText: result.Summary);
            PublishSessionCompletion(session, result.Summary, correlation);
        });
    }

    private static RunPartResult BuildSessionCompletion(RdpChannelSession session, RdpChannelTick tick, bool stopped, bool abnormal)
    {

        var status = tick.Status;
        var tag = session.DisplayName;

        // 汇总正文优先取 Finished 事件的 Message。不要用 status.StatusText ——
        // 常驻代理 1Hz 的 idle 心跳会把它覆盖成「代理在线，等待指令。」，
        // 日志里已实证这个竞态真的命中过（汇总通知正文变成了一句废话）。
        var summary = status?.Events.LastOrDefault(e => e.Kind == RdpEventKinds.Finished)?.Message;
        if (string.IsNullOrWhiteSpace(summary))
        {
            summary = string.IsNullOrWhiteSpace(status?.StatusText) ? "全部任务结束" : status!.StatusText;
        }

        // 「手动停止」不是异常：代理对停止请求同样以 abnormal 收尾
        // （旧副本更是直接把停止写成「已完成（有异常）」）。
        // 主控端自己下发过停止请求，就按"停止"记 —— 与本地执行组的判定保持一致。
        if (stopped)
        {
            summary = "已手动停止（本轮未跑完）";
        }

        // 异常时把"哪个任务、为什么"一并收回：状态栏与运行日志都要能说出来
        var reasons = abnormal ? CollectSessionAbnormalReasons(session, status) : null;

        return new RunPartResult($"通道「{tag}」", true, abnormal, summary, reasons, stopped);
    }

    private void PublishSessionCompletion(RdpChannelSession session, string summary, string commandId)
    {
        RunCompletionStep("dispatch.channel-completion-notification", commandId, () =>
        {
            if (RdpSettings.NotifyOnChannelDone && !NotificationService.ShowSummary($"Yomori：通道「{session.DisplayName}」任务结束", summary, commandId))
            {
                FailureLog.Write("dispatch.channel-completion-notification-rejected", correlation: commandId);
                WarnNotificationOnce();
            }
        });

        var finishMode = SessionFinishModes.Keep;
        if (!session.PreserveStallSession)
            RunCompletionStep("dispatch.resolve-session-finish", commandId, () => finishMode = TaskTypeResolver.ResolveSessionFinish(
                TaskScopePlanner.TasksForScope(Tasks, session.ChannelId).Where(TaskCompatibilityGuard.IsEffectivelyEnabled)));
        RunCompletionStep("dispatch.log-channel-completion", commandId, () =>
            AppendChannelLog(session, $"远程执行结束：{summary}（会话处理方式：{SessionFinishModes.Label(finishMode)}）。"));
        RunCompletionStep("dispatch.release-finished-surface", commandId, () => ScheduleSurfaceReleaseAfterFinish(session, finishMode, commandId));
    }

    /// <summary>
    /// 从一条通道本轮的事件流里捞出异常任务的结束原因。
    ///
    /// <para>代理的 Finished 事件正文只有「已完成（有异常）」这一句 —— 那是结论、不是原因。
    /// 真正的原因在带 <c>IsAbnormal</c> 的 TaskDone 事件里（`启动失败，已跳过` /
    /// `脚本不存在，已跳过` / `超时处理：…`），任务名单独放在 <c>TaskName</c> 上。</para>
    ///
    /// <para>优先读主控端累积的 <see cref="RdpChannelSession.Events"/>（它跨 idle 心跳保留），
    /// 拿不到再退回本次 tick 的快照；两者都没有就明说"没有具体原因"，
    /// 而不是拿收尾语冒充原因。</para>
    /// </summary>
    private static IReadOnlyList<string> CollectSessionAbnormalReasons(RdpChannelSession session, RdpStatus? status)
    {
        IEnumerable<RdpTaskEvent> source = session.Events.Count > 0
            ? session.Events
            : status?.Events ?? new List<RdpTaskEvent>();

        var reasons = session.StallReasons.Take(RunSummary.MaxReasons).ToList();
        string? finished = null;

        foreach (var ev in source)
        {
            if (!ev.IsAbnormal)
            {
                continue;
            }

            if (ev.Kind == RdpEventKinds.Finished)
            {
                finished ??= ev.Message;
                continue;
            }

            if (ev.Kind != RdpEventKinds.TaskDone)
            {
                continue;
            }

            var name = string.IsNullOrWhiteSpace(ev.TaskName) ? "（未知任务）" : ev.TaskName.Trim();
            var detail = string.IsNullOrWhiteSpace(ev.Message) ? "异常结束" : ev.Message.Trim();
            var line = ev.Result.Code is "preview_stall" or "preview_stall_cleanup_unconfirmed" ? ev.Headline : $"任务「{name}」{detail}";

            if (!reasons.Contains(line) && reasons.Count < RunSummary.MaxReasons)
            {
                reasons.Add(line);
            }
        }

        if (reasons.Count == 0)
        {
            reasons.Add(string.IsNullOrWhiteSpace(finished)
                ? "代理没有上报具体原因（详见「运行日志」里该通道的输出）"
                : $"代理只报告了「{finished.Trim()}」，没有具体任务原因（详见「运行日志」里该通道的输出）");
        }

        return reasons;
    }

    /// <summary>
    /// 一条通道收尾后的交接：还有别的通道在跑就把界面切到那条，全跑完才停轮询、落终态。
    /// </summary>
    private void FinishChannel(RdpChannelSession session)
    {
        if (!ReferenceEquals(_activeSession, session) || _runBatch.PendingCount <= 0)
        {
            return;
        }

        // 正在展示的这条已结束 → 切到还没结束的那条，用户不至于盯着一个静止的卡片
        var next = _sessions.FirstOrDefault(s => s.IsRemote && s.HasCommand && s != session);
        if (next is not null)
        {
            ActiveSession = next;
        }
    }

    /// <summary>
    /// 本轮执行的一块（本地执行算一块，每条远程通道各算一块）跑完。
    /// 归零才停轮询、刷终态、放行自动退出 —— 多通道并行时"一部分结束"不等于"整轮结束"。
    /// </summary>
    private void FinishRunPart(RdpChannelSession session, RunPartResult result, string correlation, Action? publish = null)
    {
        var batch = _runBatch;
        if (!batch.TryCompleteAndRetire(session, result,
            () => ReleaseCalendarDispatchSession(session),
            () => _runObserver.Complete(batch, session, result),
            () => EndStallPreview(session),
            session.ReleaseEndpointLease)) return;
        FailureLog.Write(result.Stopped ? "run.part-stopped" : result.Abnormal ? "run.part-failed" : "run.part-completed",
            correlation: correlation, level: result.Abnormal ? FailureLog.Level.Error : FailureLog.Level.Info,
            observations: batch.PendingCount);
        if (publish is not null) RunCompletionStep("run.publish-part-result", correlation, publish);
        if (!ReferenceEquals(batch, _runBatch)) return;

        if (batch.PendingCount > 0)
        {
            RunCompletionStep("run.publish-part-panel", correlation, RaisePanelChanged);
            if (session.IsRemote) RunCompletionStep("run.select-next-channel", correlation, () => FinishChannel(session));
            return;
        }
        if (!batch.TryFinalizeAndRetire(
            () => CancelCalendarDispatchConvergence("dispatch.calendar-convergence-complete", batch.Id),
            () => _runObserver.Release(batch.Id))) return;

        batch.MarkEnded(DateTimeOffset.Now);
        var mayExit = Config.AutoExitAfterDone && !batch.StoppedOrError;
        RunCompletionStep("run.stop-polling", batch.Id, StopRdpPolling);
        RunCompletionStep("run.finalize-summary", batch.Id, () => FinalizeRunSummary(batch));
        RunCompletionStep("run.clear-rdp-busy", batch.Id, () => IsRdpBusy = false);
        RunCompletionStep("run.clear-running", batch.Id, () => IsRunning = false);
        if (!ReferenceEquals(batch, _runBatch)) return;
        RunCompletionStep("run.refresh-stats", batch.Id, () => RefreshStats(batch.Id));
        RunCompletionStep("run.refresh-readiness", batch.Id, RefreshRdpReadiness);
        RunCompletionStep("run.publish-remote-session", batch.Id, () => OnPropertyChanged(nameof(HasRemoteSession)));
        RunCompletionStep("run.publish-finished-panel", batch.Id, RaisePanelChanged);
        if (mayExit && ReferenceEquals(batch, _runBatch))
        {
            RunCompletionStep("run.log-auto-exit", batch.Id, () => AppendLog("已启用任务完成后自动退出程序，程序即将退出。"));
            RunCompletionStep("run.schedule-auto-exit", batch.Id, () =>
            {
                var timer = _dispatcher.CreateTimer();
                timer.IsRepeating = false;
                timer.Interval = TimeSpan.FromMilliseconds(1500);
                timer.Tick += (_, _) =>
                {
                    if (!ReferenceEquals(_runExitTimer, timer)) return;
                    _runExitTimer = null;
                    if (!ReferenceEquals(batch, _runBatch) || IsRunning) return;
                    RunCompletionStep("run.auto-exit", batch.Id, () => App.MainWindow?.RequestExit());
                };
                timer.Start();
                _runExitTimer = timer;
            });
        }
    }

    private static bool RunCompletionStep(string operation, string correlation, Action action)
    {
        try { action(); return true; }
        catch (Exception error)
        {
            FailureLog.Write(operation, error, correlation);
            return false;
        }
    }

    /// <summary>
    /// 把"上一轮 / 本轮"的汇总状态整体归零（两个启动入口共用）。
    /// 任何一项漏掉都会让上一轮的"有异常"残留到新的一轮（设置页单通道入口踩过）。
    /// </summary>
    private void ResetRunSummaryState()
    {
        _runTaskErrorCount = 0;
        _localAbnormalReasons.Clear();
        _lastRunAbnormalReasons.Clear();
        _lastRunAbnormal = false;
        _lastRunStopped = false;
    }

    /// <summary>
    /// 整轮结束定终态：**取最差**（任一异常 → 有异常）+ 一条汇总通知 + 逐块汇总日志 + 异常原因明细。
    ///
    /// 为什么不在各块收尾时直接定：多通道并行时各块完成时间不同，
    /// A 跑完就落终态会让用户以为整轮结束（而 B 其实还在跑）。
    /// 执行组登记结果后，由整轮汇总结算最终状态。
    ///
    /// 单块（只有本地、或只有一条通道）时不发汇总通知 —— 它和按块的收尾反馈完全重复；
    /// 但**异常原因明细照写日志**：那正是用户缺的信息，越少块越不该省。
    /// </summary>
    private void FinalizeRunSummary(RunBatch batch)
    {
        var parts = batch.Results;

        if (parts.Count == 0)
        {
            _lastRunAbnormal = false;
            _lastRunStopped = false;
            _lastRunAbnormalReasons.Clear();
            return;
        }

        // 多块时状态面板要显示"已完成（有异常）"—— 这里定下来，面板是计算属性、不自己判
        _lastRunAbnormal = RunSummary.HasAnyAbnormal(parts);
        _lastRunStopped = parts.Any(p => p.Stopped);

        // 异常原因一次性定下来：状态栏读它、运行日志写它、悬浮提示展开它。
        // 只写「已完成（有异常）」等于只说"出问题了"，用户仍然不知道是哪条通道、哪个任务、为什么。
        _lastRunAbnormalReasons.Clear();
        if (_lastRunAbnormal)
        {
            _lastRunAbnormalReasons.AddRange(RunSummary.ComposeReasons(parts));
            foreach (var line in _lastRunAbnormalReasons)
            {
                RunCompletionStep("run.log-abnormal-reason", batch.Id, () => AppendLog("[异常] " + line));
            }
        }

        if (parts.Count > 1)
        {
            var body = RunSummary.ComposeHeadline(parts);
            RunCompletionStep("run.log-summary", batch.Id, () => AppendLog($"[汇总] {body}"));
            foreach (var line in RunSummary.ComposeLines(parts))
            {
                RunCompletionStep("run.log-part-summary", batch.Id, () => AppendLog("[汇总] " + line));
            }

            if (RdpSettings.NotifyOnAllDone)
            {
                RunCompletionStep("run.summary-notification", batch.Id, () =>
                {
                    if (NotificationService.ShowSummary(RunSummary.Title, body, batch.Id)) return;
                    FailureLog.Write("run.summary-notification-rejected", correlation: batch.Id);
                    WarnNotificationOnce();
                });
            }
        }

    }

    /// <summary>系统通知注册不可用这件事只提示一次，免得每条任务完成都往日志里灌一行。</summary>
    private bool _notificationWarned;

    private void WarnNotificationOnce()
    {
        if (_notificationWarned)
        {
            return;
        }

        _notificationWarned = true;
        var reason = NotificationService.LastError;
        AppendLog(reason.Length > 0
            ? $"⚠ 系统通知提交未确认（{reason}）。完成结果可在应用状态和运行日志中查看。"
            : "⚠ 系统通知提交未确认。完成结果可在应用状态和运行日志中查看，投递原因见诊断日志。");
    }

    /// <summary>本地执行时每完成一个任务也发通知（由设置开关控制）。</summary>
    private void OnRunnerTaskCompleted(object? sender, TaskCompletedInfo info) => PostLocalRunner(sender, () =>
    {
        if (!ReferenceEquals(_runner, sender)) return;
        var done = new RdpTaskEvent { Kind = RdpEventKinds.TaskDone, TaskName = info.Name, Message = info.Status ?? "",
            IsAbnormal = info.IsAbnormal, ElapsedSeconds = info.ElapsedSeconds };
        AppendLog(info.IsAbnormal ? done.Headline : $"任务完成：{info.Name}（{FormatHelper.FormatSeconds(info.ElapsedSeconds)}）{info.Status}");

        // 异常任务的结束原因就地留一份：本地组收尾时并进整轮汇总，
        // 让状态栏的「有异常」能说出是哪个任务、为什么（原来只剩一个计数）。
        if (info.IsAbnormal)
        {
            AddLocalAbnormalReason(
                $"任务「{info.Name}」{(string.IsNullOrWhiteSpace(info.Status) ? "异常结束" : info.Status.Trim())}");
        }

        if (RdpSettings.NotifyLocalTaskDone &&
            !(done.Result.Stage == "skipped"
                ? NotificationService.Show($"任务已跳过（{info.Index}/{info.Total}）", done.Headline, _runBatch.Id, info.Index)
                : NotificationService.ShowTaskDone(info.Name, info.Index, info.Total, info.ElapsedSeconds, info.IsAbnormal, _runBatch.Id)))
        {
            FailureLog.Write("run.local-task-notification-rejected", correlation: _runBatch.Id, code: info.Index);
        }
    });

    /// <summary>记一条本地异常原因（去重、有上限）。并发组下可能从工作线程回调，但外部已 <c>Post</c> 到 UI 线程。</summary>
    private void AddLocalAbnormalReason(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason) || _localAbnormalReasons.Contains(reason))
        {
            return;
        }

        if (_localAbnormalReasons.Count >= RunSummary.MaxReasons)
        {
            return;
        }

        _localAbnormalReasons.Add(reason);
    }
}
