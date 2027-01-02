// -*- coding: utf-8 -*-
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Yomori.Services;

namespace Yomori;

/// <summary>
/// 自定义入口点（配 DISABLE_XAML_GENERATED_MAIN 使用）。
///
/// 为什么要自己写 Main：
///   WinUI 3 的自动生成 Main 只做「启动 XAML 运行时」一件事，
///   一旦 XAML 初始化失败（例如运行在非交互式窗口站、缺少桌面会话），
///   进程就直接退出，App 的异常处理根本没机会执行，连日志都留不下。
///   实测表现就是「代理被拉起后进程秒退、什么线索都没有」。
///
///   自己接管 Main 之后，可以在 XAML 之前先把「谁在启动、在什么环境启动」落到日志，
///   这样即使后面崩了，也能从日志里看出原因。
/// </summary>
public static class Program
{
    internal static Guid? HostWorkspace { get; private set; }
    internal static string? WorkspaceRun { get; private set; }

    /// <summary>M5/M6 自检：--embed-vm host user password 走正式 VM 连接路径（client_mode=embedded）。</summary>
    public static string[]? EmbedVmArgs { get; private set; }
    public static bool EmbedNoKeys { get; private set; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appID);

    /// <summary>
    /// 提权被拒时的兜底对话框。
    ///
    /// 为什么用 MessageBoxW 而不是项目里常用的 <c>DialogHelper.ShowAsync</c>（ContentDialog）：
    /// 走到这里 XAML 运行时还没起来（崩溃日志装完、界面没建），而 ContentDialog 依赖 XAML 就绪，
    /// 用它会在最需要提示的场合抛异常。MessageBox 是纯 Win32，与运行时无关，最稳。
    ///
    /// 局部声明而非放进 NativeMethods：只有这一处用，凑进公共类反而让那儿的"全项目 P/Invoke 收口"
    /// 名不副实（顺带也免了冒烟 RdpNativeAbiCheck 那边跟着改）。
    /// </summary>
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    private const uint MB_OK = 0x00000000;
    private const uint MB_YESNOCANCEL = 0x00000003;
    private const uint MB_YESNO = 0x00000004;
    private const uint MB_ICONWARNING = 0x00000030;
    private const uint MB_DEFBUTTON2 = 0x00000100;
    private const uint MB_DEFBUTTON3 = 0x00000200;
    private const int IDYES = 6;
    private const int IDNO = 7;

    /// <summary>
    /// 任务栏 / 任务栏分组 / 通知归属用的 AppUserModelID。
    ///
    /// 必须是**稳定**的一串：改掉它，用户固定过的快捷方式、任务栏分组、跳转列表都会失联重排。
    /// 命名按惯例用反向域名式，别跟 Company/Product 随手改。
    ///
    /// 取值直接引用 <see cref="Services.NotificationService.Aumid"/> —— 通知身份与任务栏身份
    /// 必须完全一致（Toast 与任务栏分组都按它归属），常量定义只留一处。
    /// </summary>
    private const string AppUserModelId = Services.NotificationService.Aumid;

    /// <summary>
    /// 给本进程打上显式 AppUserModelID。
    ///
    /// unpackaged（WindowsPackageType=None）模式没有 MSIX 清单替我们声明 AUMID，
    /// 不显式设置的话任务栏只认"所有 unpackaged Win32 共享同一段无名身份"：
    ///   · 任务栏可能不显示图标，退回 exe 自己的默认图标；
    ///   · 多窗口 / 多实例被并进同一个无名分组；
    ///   · 固定到任务栏后再换图标，缓存的旧位图不会跟着刷新。
    ///
    /// 必须在 Application.Start（进而创建第一个窗口）**之前**调：身份是进程级属性，
    /// 窗口创建完再补，任务栏已经按旧身份登记过了。
    ///
    /// 设置失败时记录原因，图标沿用 exe 内嵌图标（ApplicationIcon）。
    /// </summary>
    private static void ApplyAppUserModelId()
    {
        try
        {
            var result = SetCurrentProcessExplicitAppUserModelID(AppUserModelId);
            if (result < 0) FailureLog.Write("app.set-user-model-id", code: result, level: FailureLog.Level.Warning);
        }
        catch (Exception error)
        {
            FailureLog.Write("app.set-user-model-id", error, level: FailureLog.Level.Warning);
        }
    }

    [STAThread]
    private static void Main(string[] args)
    {
        var stage = "app.parse-startup";
        try { Run(args, ref stage); }
        catch (Exception) when (stage is "app.parse-startup" or "app.workspace-launch" or "app.workspace-xaml")
        {
            // 此时还未进入旧主控。不要记录参数、异常中的路径或写入旧主控的退出标记。
            Environment.ExitCode = 1;
            MessageBoxW(IntPtr.Zero, stage == "app.workspace-xaml"
                ? "独立工作区界面启动失败。请检查应用组件是否完整，修复后重试。"
                : "无法完成启动检查。请检查工作区目录权限和应用组件后重试。",
                "Yomori — 启动失败", MB_OK | MB_ICONWARNING);
        }
        catch (Exception error)
        {
            FailureLog.Write(stage, error);
            try { CrashLog.MarkStartupFailure(); }
            catch (Exception markerError) { FailureLog.Write("app.mark-startup-failure", markerError); }
            if (stage == "app.start-xaml")
            {
                try { DiagnosticRun.Finish(startupFailure: true); }
                catch (Exception finishError) { FailureLog.Write("app.finish-failed-run", finishError); }
                AppPaths.WriteStartupError(error);
            }
            ExitWithDiagnostics(1);
        }
        finally { FailureLog.FlushPending(force: true, waitForWriter: false); }
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void ExitWithDiagnostics(int code, string? operation = null)
    {
        if (code != 0 && operation is not null) FailureLog.Write(operation + ".exit", code: code);
        FailureLog.FlushPending(force: true, waitForWriter: false);
        Environment.Exit(code);
    }

    private static void Run(string[] args, ref string stage)
    {
        if (args.Length == 0 || args is ["--host-workspace", ..])
        {
            stage = "app.workspace-launch";
            Guid workspace;
            string? run = null;
            if (args.Length == 0)
            {
                if (!StartupRouting.TryResolveDefault(WorkspaceLaunchStore.GetOrCreate, WorkspaceLaunchStore.List,
                    AskWorkspaceRecovery, out workspace))
                {
                    Environment.ExitCode = 1;
                    return;
                }
            }
            else if (!StartupRouting.TryParseWorkspace(args, out workspace, out run))
            {
                Environment.ExitCode = 2;
                return;
            }
            HostWorkspace = workspace;
            WorkspaceRun = run;
            stage = "app.workspace-xaml";
            Application.Start(_ =>
            {
                var queue = DispatcherQueue.GetForCurrentThread();
                SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(queue));
                new App();
            });
            return;
        }
        // 部署和诊断工具原本会在整组参数中查找开关。只允许独立、完整的调用进入原处理程序。
        var worker = args is [TaskLogModelWire.WorkerArgument, ..];
        var installMcp = args is ["--install-mcp-defaults"];
        var deploy = args.Length == 1 && AgentAutoDeploy.IsInvocation(args);
        var diagnose = args.Length == 1 && RdpDiagnoseCli.IsInvocation(args);
        var agent = StartupRouting.IsLegacyAgent(args);
        var host = StartupRouting.IsRdpHost(args);
        if (args is ["--legacy-ui"])
        {
            if (MessageBoxW(IntPtr.Zero,
                "旧主控使用原有配置，已启用的日历计划可能自动执行任务。确定要打开旧主控吗？",
                "Yomori — 打开旧主控", MB_YESNO | MB_ICONWARNING | MB_DEFBUTTON2) != IDYES) return;
        }
        else if (!worker && !installMcp && !deploy && !diagnose && !agent && !host && !StartupRouting.IsGraphicsProbe(args))
        {
            Environment.ExitCode = 2;
            return;
        }

        stage = "app.configure-startup-logging";
        FailureLog.Configure(AppPaths.LogDir);
        if (worker)
        {
            stage = "app.log-model-worker";
            Environment.ExitCode = TaskLogModelWorker.Run(args);
            if (Environment.ExitCode != 0) FailureLog.Write("app.log-model-worker-exit", code: Environment.ExitCode);
            return;
        }
        // 启动伊始即注册扩展代码页（CP936/CP950 等），避免新机首次执行 schtasks / taskkill / netsh
        // 时 ProcessHelper 因尚未触达其他类的静态构造而把 OEM 中文错误输出误当 UTF-8 解成乱码。
        stage = "app.register-code-pages";
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        // 旧的登录自启项可能仍指向主控程序。收到旧参数时直接退出。
        if (agent)
        {
            FailureLog.Write("app.legacy-agent-invocation");
            return;
        }

        // 安装器专用：不启动 UI、监听器或代理，也不沿开发目录向上查找配置。
        if (installMcp)
        {
            stage = "app.install-mcp-defaults";
            if (!RdpSessionService.IsElevated)
            {
                FailureLog.Write("app.install-mcp-not-elevated");
                Environment.ExitCode = 1;
                return;
            }
            var path = Path.Combine(AppContext.BaseDirectory, AppPaths.ConfigFileName);
            Environment.ExitCode = new ConfigManager(path).TryInstallMcpDefaults() ? 0 : 1;
            if (Environment.ExitCode != 0) FailureLog.Write("app.install-mcp-defaults-rejected", code: Environment.ExitCode);
            return;
        }

        stage = "app.install-crash-handler";
        CrashLog.Install();
        stage = "app.check-elevation";
        if (!RdpSessionService.IsElevated)
        {
            // 安装时自动部署是无人值守的：被拒时只留日志与退出码，绝不弹这个对话框
            // （调用方在安装向导后面，静默安装时连向导都没有，弹出来只会把安装卡住）。
            if (deploy)
            {
                stage = "app.deploy-agent";
                ExitWithDiagnostics(AgentAutoDeploy.Run(), stage);
            }

            stage = "app.report-elevation-refused";
            ReportElevationRefused();
            return;
        }

        // M5/M6 自检：--embed-vm host user password [--embed-nokeys]
        var probe = Array.IndexOf(args, "--embed-vm");
        if (probe >= 0)
        {
            EmbedVmArgs = args[(probe + 1)..(probe + 4)];
            EmbedNoKeys = Array.Exists(args, a => a == "--embed-nokeys");
        }

        // 通道宿主（<c>--rdp-host</c>）：一个通道一个进程，承载该通道的 mstscax。
        //
        // 与代理同样在 Application.Start 之前分流、不进 WinUI —— 宿主只做「建窗口 +
        // 承载 ActiveX + 渲染」，不需要 XAML 运行时。
        //
        // 必须放在单实例闸门之前：宿主要按通道开多个，若走 SingleInstance.TryClaim，
        // 第二个宿主会被交接逻辑叫回主控、根本起不来。
        if (host)
        {
            stage = "app.rdp-host";
            ExitWithDiagnostics(RdpHostMain.Run(args), stage);
        }

        // 安装时自动部署（安装程序在文件铺完后调 `Yomori.exe --deploy-agent`）。
        //
        // 三条约束都跟"无人值守"有关：
        //   ① 弹窗一律不要：调用方是安装向导，静默安装时连向导都没有，弹出来只会把安装卡住；
        //   ② 不参与单实例、不打 AUMID：它是个一次性任务，退出码才是结论，
        //      更不能因为"用户正开着主控端"就被交接逻辑叫回去；
        //   ③ 自己判管理员权限（见 AgentAutoDeploy.RunCore）—— 走不到下面那段
        //      ReportElevationRefused，否则被拒时会弹一个没人看得见的消息框。
        if (deploy)
        {
            stage = "app.deploy-agent";
            ExitWithDiagnostics(AgentAutoDeploy.Run(), stage);
        }

        // RDP 解锁的无界面诊断（计划书 M4）：只读检测 + 事务账本，退出码即结论。
        // 和 --deploy-agent 一样在单实例之前分流：它是查询任务，不该因为
        // 「用户正开着主控端」就被交接逻辑叫回去，也不需要窗口。
        if (diagnose)
        {
            stage = "app.rdp-diagnose";
            ExitWithDiagnostics(RdpDiagnoseCli.Run(), stage);
        }

        ApplyAppUserModelId();

        // 单实例：窗口能收进状态栏之后，程序"看不见但还在跑"，用户很容易再双击一次 exe。
        // 没有这道闸门就是两个进程、两个托盘图标、两套任务（两条脚本可能抢同一个存档）。
        // 必须放在创建窗口之前：已有实例时把它的窗口叫出来，本进程立刻退出。
        stage = "app.claim-main-instance";
        if (!SingleInstance.TryClaim())
        {
            SingleInstance.SignalExisting();
            return;
        }

        stage = "app.begin-main-run";
        if (SingleInstance.IsOwner)
        {
            DiagnosticRun.StartForPrimary(AppPaths.LogDir);
            CrashLog.BeginPrimaryRun();
        }

        stage = "app.start-xaml";
        Application.Start(_ =>
        {
            var queue = DispatcherQueue.GetForCurrentThread();
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(queue));
            new App();
        });
        stage = "app.finish-main-run";
        DiagnosticRun.Finish();
    }

    /// <summary>
    /// UAC 被拒绝时给用户一句能看懂的说明，然后退出。
    ///
    /// 提权本身已交给 app.manifest 的 <c>requireAdministrator</c> 声明式完成
    /// （双击时由系统直接弹 UAC，不存在"先起普通权限进程再拉第二个"那套双进程毛刺），
    /// 所以这里**不再自己 runas 重启** —— 那套逻辑已经不需要，且留着会在
    /// "已经是管理员"时白白多跑一次。
    ///
    /// 走到这里只有一种可能：用户在 UAC 上点了「否」，或者进程被非交互式宿主拉起
    /// （UAC 弹不出来）。两种情况下继续跑都没有意义 ——
    /// 程序要往安装目录写 config.json / logs / runtime_stats，还要写 ProgramData 部署会话代理，
    /// 标准用户都做不了，跑起来只会在后续某处报一个跟"权限"八竿子打不着的错，
    /// 用户很难反推回真正原因（这跟 MEMORY「权限误报」那条同一个教训）。
    /// 这里直接说清楚，并给出正确做法。
    ///
    /// 代理模式（--rdp-agent）不适用：它由任务计划程序以最高权限拉起，
    /// 拿到的本来就是管理员令牌，进到这里说明环境异常，但也别弹窗打断 ——
    /// 没人看得见弹窗，只会把日志写下来就算。
    /// </summary>
    private static void ReportElevationRefused()
    {
        AppPaths.WriteStartupError(new InvalidOperationException(
            "进程未以管理员权限运行（UAC 被拒绝或无法交互），主控端无法写入安装目录与 ProgramData。"));

        try
        {
            // 提权被拒时还没起 XAML 运行时，不能用 ContentDialog（那需要 XAML 就绪）。
            // 这里退到最朴素可靠的通道：系统消息框。
            var result = MessageBoxW(
                IntPtr.Zero,
                "Yomori需要管理员权限才能运行。\n\n"
                + "原因：要写入安装目录（配置与日志）与 ProgramData（部署会话代理），这些位置标准用户没有权限。\n\n"
                + "请关闭本窗口，然后右键程序图标 →「以管理员身份运行」。",
                "Yomori — 需要管理员权限",
                MB_OK | MB_ICONWARNING);
            if (result == 0) FailureLog.Write("app.elevation-message-box", code: Marshal.GetLastPInvokeError());
        }
        catch (Exception error)
        {
            FailureLog.Write("app.elevation-message-box", error);
        }

        ExitWithDiagnostics(3, "app.elevation-refused");
    }

    private static StartupRouting.Answer AskWorkspaceRecovery(string prompt)
    {
        return MessageBoxW(IntPtr.Zero, prompt, "Yomori — 默认工作区不可用",
            MB_YESNOCANCEL | MB_ICONWARNING | MB_DEFBUTTON3) switch
        {
            IDYES => StartupRouting.Answer.Yes,
            IDNO => StartupRouting.Answer.No,
            _ => StartupRouting.Answer.Cancel
        };
    }
}
