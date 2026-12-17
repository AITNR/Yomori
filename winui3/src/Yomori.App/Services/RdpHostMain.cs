// -*- coding: utf-8 -*-
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>
/// RDP 通道宿主进程入口（<c>--rdp-host</c>）。
///
/// <para><b>为什么单独一个进程：</b>同一进程内并存两个 mstscax 实例会在控件自身的渲染线程里
/// 跳到空函数指针（<c>0xC0000005</c> / <c>rip=0</c>），2026-11-29 用调试器抓到两份逐帧一致的转储。
/// 单实例运行 17 分钟无异常，双实例最短 1 分 05 秒即崩 —— 结论是控件内部存在进程级共享状态。
/// 一个通道一个宿主进程，既消除该共享，也顺带让音频会话可按进程独立静音。</para>
///
/// <para><b>为什么不进 WinUI：</b>本进程只做「建窗口 + 承载 ActiveX + 渲染」，
/// 不引用任何 XAML 类型。与 <c>--rdp-agent</c> 同样在 <c>Application.Start</c> 之前分流，
/// 省掉数十 MB 的 XAML 运行时开销。</para>
///
/// <para><b>窗口形态：</b>宿主窗口为顶层 <c>WS_POPUP</c>，<b>不是</b>主控的子窗口。
/// 跨进程 <c>SetParent</c> 会把两个进程的 GUI 线程并进同一输入队列，主控卡顿时画面跟着冻，
/// 隔离就只剩一半。位置由主控经 IPC 下发屏幕坐标，本进程自行 <c>SetWindowPos</c>。</para>
/// </summary>
internal static class RdpHostMain
{
    /// <summary>命令行开关。</summary>
    public const string SwitchName = "--rdp-host";

    /// <summary>
    /// 纹理模式开关：建「无边框顶层 + DWM 隐身」的宿主窗口，并在 ready 里上报可捕获句柄。
    ///
    /// <para>不带这个开关时行为与原来完全一致（主控窗口的跨进程子窗口），
    /// 三种既有连接方式不受影响。</para>
    /// </summary>
    public const string PresentationCaptureSwitch = "--capture";

    /// <summary>可选：<c>--geom x,y,w,h</c>，不传则按通道分辨率居中显示。</summary>
    private const string GeometrySwitch = "--geom";

    /// <summary>
    /// 连上并静置一段时间后回收一次本进程工作集。
    ///
    /// <para><b>为什么要做：</b>连接期会一次性提交一大批冷页（解码缓冲池、D3D 资源、
    /// 控件初始化），之后这些页基本不再被访问。留着只让任务管理器的数字难看，
    /// 而系统自己的工作集回收是慢慢来的 —— 主动刷一次能立刻把常驻压下去。</para>
    ///
    /// <para><b>为什么只做一次：</b>反复刷会把刚用热的页也赶走，反而制造缺页。
    /// 每个连接周期做一次即可，重连后重新计时。</para>
    ///
    /// <para>⚠️ 只降常驻（工作集），不改变提交量 —— 提交量要降只能减少分配。</para>
    /// </summary>
    private static void TrimWorkingSetOnceConnected(MstscaxSurface surface)
    {
        if (surface.State != MstscaxSurfaceState.Connected)
        {
            // 断开/重连：允许下一个连接周期再刷一次
            s_connectedSinceTicks = 0;
            s_trimmedThisConnection = false;
            return;
        }

        if (s_connectedSinceTicks == 0)
        {
            s_connectedSinceTicks = Environment.TickCount64;
        }

        if (s_trimmedThisConnection)
        {
            return;
        }

        // 静置 15 秒：覆盖首帧刷新与合作 D3D 初始化，避免把刚开始用的页刷走
        if (Environment.TickCount64 - s_connectedSinceTicks < TrimDelayMs)
        {
            return;
        }

        s_trimmedThisConnection = true;
        if (WorkingSetTrimmer.TryTrim(s_channelId) is { } trimmed)
        {
            Log(trimmed.After is { } after
                ? $"[memory] 工作集回收 {trimmed.Before} → {after} MiB（连接后静置 {TrimDelayMs / 1000} 秒）"
                : $"[memory] 工作集已回收，回收前为 {trimmed.Before} MiB，后续采样失败。");
        }
        else
        {
            Log("[memory] 工作集回收未完成，失败阶段和系统错误码已写入诊断日志。");
        }
    }

    /// <summary>主控窗口句柄：作为本窗口的 owner。owned 窗口恒在 owner 之上，且随 owner 最小化。</summary>
    public const string OwnerSwitch = "--owner";

    /// <summary>主控侧本次会话分配的独立命名管道名。</summary>
    public const string PipeSwitch = "--pipe";

    /// <summary>主控进程 PID：主控异常退出时宿主立即自动退出，不留孤儿进程与白块窗口。</summary>
    public const string ParentPidSwitch = "--parent-pid";

    /// <summary>1 Hz 状态轮询（控件的 Connected 属性不可信，靠 Poll 做跃迁判定）。</summary>
    private const int PollTimerId = 1;

    private const int PollIntervalMs = 1000;

    /// <summary>
    /// 跟随定时器：按主控窗口当前位置重算宿主屏幕坐标。
    ///
    /// <para>拖动/缩放主控时，若靠主控每帧发 IPC 来定位，链路里每一环都加一帧延迟，
    /// 画面会明显追不上窗口。改成宿主自己按 16 ms 节奏重算：主控零消息，
    /// 跟随精度只受定时器精度限制（Windows 定时器典型 15.6 ms）。</para>
    /// </summary>
    private const int FollowTimerId = 2;

    private const int FollowIntervalMs = 16;

    /// <summary>IPC 唤醒消息（WM_APP + 1）。由管道读线程 PostThreadMessage 投递到消息泵。</summary>
    private const uint WmIpcWake = 0x8000 + 1;

    private static string? s_logPath;
    private static readonly object s_logLock = new();
    private static readonly FailureLog.RepeatedFailure s_logFailure = new("rdp-host.write-log");

    private static string s_channelId = string.Empty;
    private static NamedPipeClientStream? s_pipe;
    private static StreamWriter? s_pipeOut;
    private static readonly object s_pipeLock = new();
    private static readonly ConcurrentQueue<MstscaxHostIpc.Command> s_pending = new();
    private static uint s_mainThreadId;
    private static volatile bool s_ipcOnline;
    private static volatile bool s_closingIpc;
    private static bool s_ownMutedApplied;
    private static MstscaxSurfaceState s_lastState = MstscaxSurfaceState.Idle;

    // ---- 跟随定位状态（主控客户区相对矩形 → 实时屏幕坐标）----
    private static MstscaxSurface? s_surface;
    private static IntPtr s_ownerHwnd;
    private static int s_relX;
    private static int s_relY;
    private static int s_relCx;
    private static int s_relCy;
    private static bool s_boundsVisible;
    private static int s_lastScreenX = int.MinValue;
    private static int s_lastScreenY = int.MinValue;
    private static int s_lastCx = int.MinValue;
    private static int s_lastCy = int.MinValue;

    /// <summary>连上之后补刷父窗口的次数（最多 3 次，之后停手）。</summary>
    private static int s_parentRefreshCount;

    /// <summary>收到了 connect 指令但窗口还没定位，等 bounds 到达后再连。</summary>
    private static bool s_pendingConnect;

    /// <summary>本宿主是否纹理模式（无边框顶层 + DWM 隐身）。</summary>
    private static bool s_captureMode;

    /// <summary>连接后静置多久再回收工作集（毫秒）。</summary>
    private const int TrimDelayMs = 15000;

    private static long s_connectedSinceTicks;
    private static bool s_trimmedThisConnection;

    public static bool IsInvocation(string[] args)
    {
        foreach (var arg in args)
        {
            if (string.Equals(arg, SwitchName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static int Run(string[] args)
    {
        var channelId = GetOption(args, SwitchName);
        if (string.IsNullOrWhiteSpace(channelId))
        {
            FailureLog.Write("rdp-host.missing-channel", code: 2);
            try { Console.Error.WriteLine("用法：Yomori.exe --rdp-host <channelId> [--geom x,y,w,h]"); }
            catch (Exception error) { FailureLog.Write("rdp-host.write-usage", error, code: 2); }
            return 2;
        }

        s_channelId = channelId;

        try
        {
            if (channelId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                FailureLog.Write("rdp-host.invalid-channel", code: 2);
                return 2;
            }
            s_logPath = Path.Combine(AppPaths.LogDir, $"rdp-host-{channelId}.log");
            Log($"=== rdp-host 启动 === channel={channelId} pid={Environment.ProcessId}");
            var result = RunCore(channelId, args);
            if (result != 0) FailureLog.Write("rdp-host.exit", correlation: channelId, code: result);
            return result;
        }
        catch (Exception ex)
        {
            FailureLog.Write("rdp-host.run", ex, channelId);
            Log($"!! 未处理异常：{ex.GetType().Name}: {ex.Message}");
            Log(ex.StackTrace ?? string.Empty);
            return 1;
        }
        finally
        {
            CloseIpc();
            lock (s_logLock) s_logFailure.End(recovered: false);
            FailureLog.FlushPending(force: true, waitForWriter: false);
        }
    }

    private static int RunCore(string channelId, string[] args)
    {
        // 单实例约束：同一通道只允许一个宿主，避免重复连接触发服务端会话互踢。
        // 若上一实例正在收尾退出，短暂等待最多 2 秒再判定。
        using var single = new Mutex(false, @"Global\yomori-rdp-host-" + channelId);
        var ownsMutex = false;
        try
        {
            ownsMutex = single.WaitOne(TimeSpan.FromSeconds(2));
        }
        catch (AbandonedMutexException error)
        {
            ownsMutex = true;
            FailureLog.Write("rdp-host.abandoned-channel-mutex", error, channelId, level: FailureLog.Level.Warning);
        }

        if (!ownsMutex)
        {
            FailureLog.Write("rdp-host.channel-mutex-timeout", correlation: channelId, elapsedMs: 2000);
            Log($"!! 通道 {channelId} 已有宿主进程在运行，本实例退出。");
            return 3;
        }

        try
        {
            return RunCoreLocked(channelId, args);
        }
        finally
        {
            try { single.ReleaseMutex(); }
            catch (Exception ex) { FailureLog.Write("rdp-host.release-mutex", ex, channelId); }
        }
    }

    private static int RunCoreLocked(string channelId, string[] args)
    {
        var config = new ConfigManager(AppPaths.ConfigPath).LoadExisting(channelId);
        var channel = config.Rdp.Channels.Find(c =>
            string.Equals(c.Id, channelId, StringComparison.OrdinalIgnoreCase));
        if (channel is null)
        {
            Log($"!! 配置里找不到通道 {channelId}");
            return 4;
        }

        Log($"通道「{channel.DisplayName}」 host={channel.Host} user={channel.User} " +
            $"desktop={channel.DesktopWidth}x{channel.DesktopHeight}");

        var password = RdpSessionService.TryLoadPassword(channel.Host, channel.User);
        if (string.IsNullOrEmpty(password))
        {
            Log("!! 未能从凭据管理器取到密码，无法连接。");
            return 5;
        }

        var (address, port) = RdpSessionService.SplitHostPort(RdpTargets.Normalize(channel.Host));
        var connectAddress = RdpTargets.ForMstscClient(address);
        if (!string.Equals(connectAddress, address, StringComparison.OrdinalIgnoreCase))
        {
            Log($"目标 {address} 直接自连会被 Windows 拒绝，改用同段环回 {connectAddress}。");
            address = connectAddress;
        }

        var userName = channel.User.Trim();
        var slash = userName.LastIndexOf('\\');
        var domain = slash > 0 ? userName[..slash] : string.Empty;
        if (slash > 0) userName = userName[(slash + 1)..];

        var surface = new MstscaxSurface(s_channelId);
        s_surface = surface;
        s_captureMode = HasSwitch(args, PresentationCaptureSwitch);

        // 关键：原生子窗口形态下，宿主窗口从**创建那一刻**就以主控窗口为父窗口（WS_CHILD），
        // 而不是建好之后再 SetParent。
        //
        // mstscax 不接受被搬父窗口 —— 建好连接之后再 reparent，它的渲染表面直接作废（实测黑屏）。
        // 反过来，带着父窗口一起 CreateWindowEx 就没有「搬家」这个动作，
        // 控件从出生到连接全程在同一个父子关系里，与主控内嵌形态完全一致。
        //
        // 纹理模式相反：宿主必须是顶层窗口（主控用 WGC 按 HWND 捕获），
        // 创建时即 DWM 隐身、不占任务栏、不抢前台，位置固定在一块有效显示器区域。
        var ownerHwnd = s_captureMode ? IntPtr.Zero : ParseOwner(args);
        s_ownerHwnd = ownerHwnd;

        var presentation = s_captureMode
            ? MstscaxPresentation.CaptureTopLevel
            : MstscaxPresentation.ChildWindow;

        if (!surface.CreateHost(channel.DesktopWidth, channel.DesktopHeight, ownerHwnd, presentation, Log))
        {
            Log($"!! 建宿主窗口失败：{surface.LastError}");
            surface.Dispose();
            return 6;
        }

        if (s_captureMode)
        {
            // 纹理模式是两层窗口：外层 STATIC 容器（cloak + WGC 捕获目标）+ 内部 ATL 子宿主（控件挂载点）。
            Log($"纹理模式宿主：外层容器 0x{surface.CaptureHwnd.ToInt64():X} " +
                $"ATL 子宿主 0x{surface.HostHwnd.ToInt64():X} cloak={surface.IsCloaked} " +
                $"（{surface.CloakDiagnostic}）");
            if (!surface.IsCloaked)
            {
                Log("!! DWMWA_CLOAK 未生效，源窗口会出现在桌面上；按计划书要求中止本次纹理模式启动。");
                surface.Dispose();
                return 8;
            }
        }
        else
        {
            Log(ownerHwnd != IntPtr.Zero
                ? $"宿主窗口已作为主控窗口 0x{ownerHwnd.ToInt64():X} 的子窗口创建"
                : "未指定主控窗口，宿主以独立顶层窗口运行（调试模式）");
        }

        Log($"宿主窗口 0x{surface.HostHwnd.ToInt64():X}，控件 0x{surface.ControlHwnd.ToInt64():X}");

        if (!surface.Configure(new MstscaxConnectOptions
            {
                Server = address,
                Port = port > 0 ? port : 3389,
                UserName = userName,
                Domain = domain,
                Password = password,
                DesktopWidth = channel.DesktopWidth,
                DesktopHeight = channel.DesktopHeight,
                SmartSizing = true,
            }, Log))
        {
            Log($"!! 下发连接参数失败：{surface.LastError}");
            surface.Dispose();
            return 7;
        }

        // 不在这里直接连接：统一由 connect IPC 指令驱动；原生窗口需先收到 bounds，
        // 纹理窗口则已在创建时定位并隐身。纹理窗口不走 --geom / 光标居中路径。
        if (!s_captureMode &&
            (ownerHwnd == IntPtr.Zero || !string.IsNullOrWhiteSpace(GetOption(args, GeometrySwitch))) &&
            !TryApplyGeometry(surface, args, channel))
        {
            Log("位置设置失败，窗口保持在默认位置。");
        }

        surface.Connected += () =>
        {
            Log("控件上报 Connected");
            SendEvent("state", "connected");
        };
        surface.LoginCompleted += () => SendEvent("loginComplete");
        surface.Disconnected += reason =>
        {
            Log($"控件上报 Disconnected：{reason}");
            SendEvent("state", Wire(surface.State), reason);
        };

        // 接管主控下发的指令。连不上则退回独立调试模式（单独跑宿主排查画面问题时会用到）。
        StartIpc(surface, args);
        StartParentProcessWatch(args);

        RunMessageLoop(surface);

        Log("消息循环结束，开始释放。");
        surface.Dispose();
        if (s_ownMutedApplied)
        {
            // 宿主与主控共用 Yomori.exe 路径；控件销毁后音频流已关闭，此时复位默认会话静音位，
            // 避免 Windows 将 Mute=true 持久化进注册表并污染后续主控 FreeRDP / direct_gpu 会话。
            if (ProcessAudioMute.SetOwnMute(false, out var restoreError, s_channelId))
            {
                s_ownMutedApplied = false;
                Log("[audio] 退出前已复原默认音频会话静音位，避免污染主控进程音量合成器。");
            }
            else
            {
                Log($"[audio] 退出前复原默认音频会话静音位失败：{restoreError}");
            }
        }
        Log("=== rdp-host 退出 ===");
        return 0;
    }

    /// <summary>
    /// 把宿主窗口挂到主控窗口名下（owner 关系）。
    ///
    /// <para><b>为什么必须设：</b>宿主是独立顶层窗口，不设 owner 时它和主控在 z 序上互不隶属 ——
    /// 用户点一下主控，主控提到前面就把画面整块盖住（表现为「画面区只有黑底」）。
    /// owned 窗口按窗口管理器规则恒排在 owner 之上，设完之后画面不会再被主控盖住；
    /// 同时 owner 最小化时 owned 窗口自动隐藏，不需要额外同步。</para>
    ///
    /// <para>句柄由主控经命令行传入（同一桌面会话内句柄跨进程有效）。</para>
    /// </summary>
    private static void ApplyOwner(MstscaxSurface surface, string[] args)
    {
        // 纹理模式：HostHwnd 是外层容器里的 ATL 子宿主，对子窗口写 GWLP_HWNDPARENT
        // 等于把子窗口从容器里摘出来，捕获与 cloak 全部失效。纹理模式从不归属主控窗口。
        if (s_captureMode)
        {
            Log("[owner] 纹理模式不设 owner，跳过。");
            return;
        }

        var raw = GetOption(args, OwnerSwitch);
        if (string.IsNullOrWhiteSpace(raw) || !long.TryParse(raw, out var value) || value == 0)
        {
            Log("[owner] 未指定主控窗口，宿主作为独立窗口运行（z 序不受主控约束）。");
            return;
        }

        var owner = new IntPtr(value);
        if (!NativeMethods.IsWindow(owner))
        {
            Log($"[owner] 主控窗口 0x{value:X} 无效，跳过归属设置。");
            return;
        }

        s_ownerHwnd = owner;

        Marshal.SetLastPInvokeError(0);
        HostNative.SetWindowLongPtrW(surface.HostHwnd, HostNative.GwlpParent, owner);
        var err = Marshal.GetLastWin32Error();
        if (err != 0)
        {
            Log($"[owner] SetWindowLongPtr 失败 err={err}");
            return;
        }

        // 改 owner 之后让窗口管理器重排一次 z 序
        NativeMethods.SetWindowPos(surface.HostHwnd, IntPtr.Zero, 0, 0, 0, 0,
            HostNative.SwpNoMove | HostNative.SwpNoSize | HostNative.SwpNoActivate);

        Log($"[owner] 宿主已归属主控窗口 0x{value:X}（画面恒在其上，随其最小化）");
    }

    /// <summary>从命令行取主控窗口句柄；无效或未指定时返回 <see cref="IntPtr.Zero"/>。</summary>
    private static IntPtr ParseOwner(string[] args)
    {
        var raw = GetOption(args, OwnerSwitch);
        if (string.IsNullOrWhiteSpace(raw) || !long.TryParse(raw, out var value) || value == 0)
        {
            return IntPtr.Zero;
        }

        var owner = new IntPtr(value);
        if (!NativeMethods.IsWindow(owner))
        {
            Log($"[owner] 主控窗口 0x{value:X} 无效，改为独立窗口运行。");
            return IntPtr.Zero;
        }

        return owner;
    }

    private static bool TryApplyGeometry(MstscaxSurface surface, string[] args, RdpChannel channel)
    {
        var geom = GetOption(args, GeometrySwitch);
        int x, y, w, h;

        if (!string.IsNullOrWhiteSpace(geom))
        {
            var parts = geom.Split(',');
            if (parts.Length == 4 &&
                int.TryParse(parts[0], out x) && int.TryParse(parts[1], out y) &&
                int.TryParse(parts[2], out w) && int.TryParse(parts[3], out h))
            {
                surface.SetWindowBounds(x, y, w, h, true);
                Log($"[geom] {w}x{h} @({x},{y})");
                return true;
            }

            Log($"[geom] 参数无效：{geom}");
        }

        // 默认：按通道分辨率、在光标所在显示器居中
        w = Math.Max(320, channel.DesktopWidth);
        h = Math.Max(240, channel.DesktopHeight);
        if (!HostNative.GetCursorPos(out var pt)) { x = 100; y = 100; }
        else { x = Math.Max(0, pt.X - w / 2); y = Math.Max(0, pt.Y - h / 2); }

        surface.SetWindowBounds(x, y, w, h, true);
        Log($"[geom] 默认 {w}x{h} @({x},{y})");
        return true;
    }

    /// <summary>
    /// 自建消息泵。宿主进程没有 XAML，也没有任何窗口来接收 <c>WM_QUIT</c>，
    /// 因此用线程定时器驱动 1 Hz 轮询，靠宿主窗口是否还存在判断退出。
    /// </summary>
    private static void RunMessageLoop(MstscaxSurface surface)
    {
        var timer = HostNative.SetTimer(IntPtr.Zero, (IntPtr)PollTimerId, PollIntervalMs, IntPtr.Zero);
        if (timer == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            FailureLog.Write("rdp-host.set-poll-timer", correlation: s_channelId, code: error);
            Log($"!! SetTimer 失败 err={error}，状态不会刷新。");
        }

        var followTimer = HostNative.SetTimer(IntPtr.Zero, (IntPtr)FollowTimerId, FollowIntervalMs, IntPtr.Zero);
        if (followTimer == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            FailureLog.Write("rdp-host.set-follow-timer", correlation: s_channelId, code: error);
            Log($"!! 跟随定时器创建失败 err={error}，拖动主控时画面不会跟随。");
        }

        try
        {
            while (true)
            {
                var r = HostNative.GetMessageW(out var msg, IntPtr.Zero, 0, 0);
                if (r == 0)
                {
                    Log("收到 WM_QUIT。");
                    break;
                }

                if (r < 0)
                {
                    var error = Marshal.GetLastWin32Error();
                    FailureLog.Write("rdp-host.get-message", correlation: s_channelId, code: error);
                    Log($"!! GetMessage 失败 err={error}");
                    break;
                }

                if (msg.message == WmIpcWake && msg.hwnd == IntPtr.Zero)
                {
                    if (!ExecuteCommands(surface))
                    {
                        Log("收到 shutdown 指令，退出消息循环。");
                        break;
                    }

                    continue;
                }

                if (msg.message == HostNative.WmTimer && msg.hwnd == IntPtr.Zero)
                {
                    if ((int)msg.wParam.ToInt64() == FollowTimerId)
                    {
                        ApplyFollowBounds(force: false);
                        continue;
                    }

                    surface.Poll(Log);

                    if (surface.State != s_lastState)
                    {
                        s_lastState = surface.State;
                        SendEvent("state", Wire(surface.State));
                    }

                    if (!s_captureMode && s_boundsVisible)
                    {
                        // 分层子窗口里的 mstscax 连上后不会主动把首帧推上去，父窗口不重绘就一直黑着
                        // （表现：连接后要拖一下窗口才有画面）。这里每秒补刷一次，成功 3 次即停；
                        // 用「定时刷新」而不是「抓帧判首帧」，是为了不碰控件的渲染表面。
                        if (surface.State == MstscaxSurfaceState.Connected && s_parentRefreshCount < 3)
                        {
                            if (surface.ForceRefreshParentWindow(Log))
                            {
                                s_parentRefreshCount++;
                            }
                        }

                        // 首次点击画面闪白：控件第一次得到焦点时做的一次性整块重绘会露出白底。
                        // 画面刷新稳定两次之后再主动给一次焦点，把这次重绘挪到用户点击之前。
                        // 只在输入已解锁时做 —— 控件 Enabled=false 时 SetFocus 不生效。
                        if (surface.State == MstscaxSurfaceState.Connected && s_parentRefreshCount >= 2)
                        {
                            surface.PrewarmFirstActivation(Log);
                        }
                    }
                    else if (!s_captureMode && s_ownerHwnd != IntPtr.Zero &&
                             surface.State is MstscaxSurfaceState.Connected or MstscaxSurfaceState.Disconnected or MstscaxSurfaceState.Failed)
                    {
                        // 首页静默连接完成后，只要页面还没进入画面页，就把宿主窗口彻底收起（SW_HIDE）
                        surface.SetWindowBounds(0, 0, 0, 0, false);
                    }

                    TrimWorkingSetOnceConnected(surface);

                    // 根窗口（纹理模式是外层容器，其他模式是 ATL 宿主）不存在就退出。
                    if (surface.RootHwnd == IntPtr.Zero || !NativeMethods.IsWindow(surface.RootHwnd))
                    {
                        Log("宿主窗口已不存在，退出消息循环。");
                        break;
                    }

                    continue;
                }

                HostNative.TranslateMessage(ref msg);
                HostNative.DispatchMessageW(ref msg);
            }
        }
        finally
        {
            if (timer != IntPtr.Zero)
            {
                HostNative.KillTimer(IntPtr.Zero, (IntPtr)PollTimerId);
            }

            if (followTimer != IntPtr.Zero)
            {
                HostNative.KillTimer(IntPtr.Zero, (IntPtr)FollowTimerId);
            }
        }
    }

    /// <summary>
    /// 按主控窗口的当前位置重算宿主的屏幕矩形。
    ///
    /// <para>锚点矩形是「相对主控客户区」存的，这里用 <c>ClientToScreen</c> 现算屏幕坐标 ——
    /// 主控被拖动或缩放时不需要发任何消息，宿主自己跟上。</para>
    ///
    /// <para>只在确有位差时调用 <c>SetWindowPos</c>，避免每 16 ms 都触发一次窗口重排。</para>
    /// </summary>
    private static void ApplyFollowBounds(bool force)
    {
        // 纹理模式：窗口不跟随主控布局，任何 SetWindowPos 都会把它挪出有效区域/改变捕获尺寸。
        if (s_captureMode) return;

        var surface = s_surface;
        if (surface is null || surface.HostHwnd == IntPtr.Zero) return;
        if (!s_boundsVisible) return;
        if (s_ownerHwnd == IntPtr.Zero || s_relCx <= 0 || s_relCy <= 0) return;

        // 已经是主控的子窗口：位置由父窗口坐标系决定，绝不能再按屏幕坐标搬它。
        // 常规路径下主控会做跨进程 SetParent，本方法只是「没挂成功」时的兜底。
        if (IsChildWindow(surface.HostHwnd)) return;

        var pt = new NativeMethods.POINT { X = s_relX, Y = s_relY };
        if (!HostNative.ClientToScreen(s_ownerHwnd, ref pt)) return;
        if (!force &&
            pt.X == s_lastScreenX && pt.Y == s_lastScreenY &&
            s_relCx == s_lastCx && s_relCy == s_lastCy)
        {
            return;
        }

        NativeMethods.SetWindowPos(surface.HostHwnd, IntPtr.Zero, pt.X, pt.Y, s_relCx, s_relCy,
            HostNative.SwpNoZOrder | HostNative.SwpNoActivate | HostNative.SwpNoOwnerZOrder);

        s_lastScreenX = pt.X;
        s_lastScreenY = pt.Y;
        s_lastCx = s_relCx;
        s_lastCy = s_relCy;
    }

    /// <summary>宿主窗口是否已被主控收成子窗口（<c>WS_CHILD</c>）。</summary>
    private static bool IsChildWindow(IntPtr hwnd)
    {
        var style = HostNative.GetWindowLongPtrW(hwnd, HostNative.GwlStyle).ToInt64();
        return (style & HostNative.WsChild) != 0;
    }

    private static string? GetOption(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    /// <summary>命令行里是否有这个**无参数**开关。</summary>
    private static bool HasSwitch(string[] args, string name)
        => Array.Exists(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 连接主控管道并启动读线程。
    ///
    /// <para>连不上不算失败：宿主仍可独立运行，只是收不到位置与指令
    /// （单独排查画面问题时会这样用）。连上之后，管道断开即视为主控已退出或崩溃，
    /// 宿主必须跟着退出，不能留下孤儿窗口。</para>
    /// </summary>
    private static void StartParentProcessWatch(string[] args)
    {
        var raw = GetOption(args, ParentPidSwitch);
        if (string.IsNullOrWhiteSpace(raw) || !int.TryParse(raw, out var parentPid) || parentPid <= 0)
        {
            if (Array.Exists(args, arg => string.Equals(arg, ParentPidSwitch, StringComparison.OrdinalIgnoreCase)))
                FailureLog.Write("rdp-host.invalid-parent-pid", correlation: s_channelId);
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                using var parent = Process.GetProcessById(parentPid);
                parent.WaitForExit();
                Log($"[ipc] 主控进程 pid={parentPid} 已退出，宿主自动收尾。");
            }
            catch (ArgumentException)
            {
                FailureLog.Write("rdp-host.parent-already-exited", correlation: s_channelId, code: parentPid, level: FailureLog.Level.Info);
                Log($"[ipc] 主控进程 pid={parentPid} 已不存在，宿主自动收尾。");
            }
            catch (Exception ex)
            {
                FailureLog.Write("rdp-host.wait-for-parent", ex, s_channelId, parentPid);
                Log($"[ipc] 无法等待主控进程 pid={parentPid}（{ex.GetType().Name}），宿主自动收尾。");
            }

            PostIpcMessage(HostNative.WmQuit, "rdp-host.post-parent-exit");
        });
    }

    private static void StartIpc(MstscaxSurface surface, string[] args)
    {
        s_mainThreadId = HostNative.GetCurrentThreadId();
        var pipeName = GetOption(args, PipeSwitch);
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            pipeName = MstscaxHostIpc.PipeName(s_channelId);
        }

        NamedPipeClientStream? client = null;
        try
        {
            client = MstscaxHostIpc.CreateClientByName(pipeName);
            client.Connect((int)MstscaxHostIpc.ConnectTimeout.TotalMilliseconds);
        }
        catch (Exception ex)
        {
            FailureLog.Write("rdp-host.connect-pipe", ex, s_channelId, level: FailureLog.Level.Warning);
            Log($"[ipc] 主控管道不可用（{ex.GetType().Name}: {ex.Message}），以独立调试模式运行。");
            try { client?.Dispose(); }
            catch (Exception closeError) { FailureLog.Write("rdp-host.close-failed-pipe", closeError, s_channelId); }
            return;
        }

        s_pipe = client;
        s_pipeOut = new StreamWriter(client, new UTF8Encoding(false)) { AutoFlush = true };
        s_ipcOnline = true;
        Log($"[ipc] 已连上主控管道 {pipeName}");

        SendEvent("ready", null, null,
            surface.HostHwnd.ToInt64(), surface.ControlHwnd.ToInt64(),
            surface.CaptureHwnd.ToInt64(),
            s_captureMode ? "capture" : "child");

        var reader = new AgentFrameReader(client);
        _ = Task.Run(() => ReadLoop(reader));
    }

    /// <summary>
    /// 管道读线程。只做「入队 + 唤醒消息泵」，不直接碰控件 ——
    /// 所有对 surface 的调用都必须在消息泵线程上执行。
    /// </summary>
    private static async Task ReadLoop(AgentFrameReader reader)
    {
        try
        {
            while (!s_closingIpc)
            {
                var line = await reader.ReadLineAsync(CancellationToken.None).ConfigureAwait(false);
                if (line is null) break;

                var cmd = MstscaxHostIpc.Read<MstscaxHostIpc.Command>(line, "rdp-host.parse-command", s_channelId);
                if (cmd is null)
                {
                    Log($"[ipc] 无法解析指令，长度 {line.Length} 字符。");
                    continue;
                }

                s_pending.Enqueue(cmd);
                PostIpcMessage(WmIpcWake, "rdp-host.post-command");
            }
        }
        catch (AgentFrameReadException error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.rdp-host-main.read-loop.bfe14328", handledRoute: true);
            if (!s_closingIpc) MstscaxHostIpc.ReportFrameFailure("rdp-host.read-command", error, s_channelId);
        }
        catch (Exception ex)
        {
            if (!s_closingIpc) FailureLog.Write("rdp-host.read-pipe", ex, s_channelId);
        }

        s_ipcOnline = false;
        if (s_closingIpc) return;
        FailureLog.Write("rdp-host.pipe-closed", correlation: s_channelId, level: FailureLog.Level.Info);
        Log("[ipc] 主控连接已断开，宿主准备退出。");
        PostIpcMessage(HostNative.WmQuit, "rdp-host.post-pipe-closed");
    }

    private static void PostIpcMessage(uint message, string operation)
    {
        if (s_mainThreadId != 0 && !HostNative.PostThreadMessageW(s_mainThreadId, message, IntPtr.Zero, IntPtr.Zero))
            FailureLog.Write(operation, correlation: s_channelId, code: Marshal.GetLastWin32Error());
    }

    /// <summary>在消息泵线程上执行排队中的指令。返回 false 表示要求退出。</summary>
    private static bool ExecuteCommands(MstscaxSurface surface)
    {
        while (s_pending.TryDequeue(out var cmd))
        {
            switch (cmd.Kind)
            {
                case "bounds":
                    // 纹理模式不跟随布局：窗口固定隐身，只驱动连接时机。
                    if (s_captureMode)
                    {
                        if (s_pendingConnect)
                        {
                            s_pendingConnect = false;
                            surface.Connect(Log);
                        }

                        break;
                    }

                    // 主控已把本窗口挂成跨进程子窗口，这里直接按父窗口客户区坐标摆放，
                    // 跟随/裁剪/最小化都由窗口管理器负责。
                    // 相对矩形仍记一份：万一没挂成功（独立调试模式）由跟随定时器兜底。
                    s_relX = cmd.X;
                    s_relY = cmd.Y;
                    s_relCx = cmd.Cx;
                    s_relCy = cmd.Cy;
                    s_boundsVisible = cmd.Value;

                    surface.SetWindowBounds(cmd.X, cmd.Y, cmd.Cx, cmd.Cy, cmd.Value);

                    if (!cmd.Value)
                    {
                        s_lastScreenX = int.MinValue;
                    }

                    Log($"[cmd] bounds {cmd.Cx}x{cmd.Cy} @({cmd.X},{cmd.Y}) visible={cmd.Value}");

                    // 之前挂起的连接：窗口现在已经在锚点位置上，可以连了
                    if (s_pendingConnect && cmd.Value && s_relCx > 0)
                    {
                        s_pendingConnect = false;
                        Log("[cmd] 窗口位置已到位，补发连接");
                        surface.Connect(Log);
                    }

                    break;

                case "input":
                    surface.SetInputEnabled(cmd.Value, Log);

                    // 解锁后立刻补一次预热：轮询里那条要等两次父窗口刷新（约 2 秒），
                    // 用户在这两秒内点画面仍会闪白。两路都会调用，surface 内部幂等。
                    if (!s_captureMode && cmd.Value && surface.State == MstscaxSurfaceState.Connected)
                    {
                        surface.PrewarmFirstActivation(Log);
                    }

                    break;

                case "connect":
                    // 原生窗口等锚点位置就绪后连接；纹理窗口创建时已在有效屏幕区域。
                    if (s_captureMode || (s_relCx > 0 && s_boundsVisible))
                    {
                        surface.Connect(Log);
                    }
                    else if (s_ownerHwnd != IntPtr.Zero)
                    {
                        // 首页启动任务等场景下页面锚点尚未可见：用全透明 + 穿透子窗口先行完成 RDP 登录，不露白块也不挂起
                        s_pendingConnect = false;
                        surface.PrepareHiddenConnect();
                        Log("[cmd] 页面锚点尚未可见，启用全透明静默子窗口先行连接");
                        surface.Connect(Log);
                    }
                    else
                    {
                        s_pendingConnect = true;
                        Log("[cmd] connect 挂起：等待主控下发窗口位置");
                    }

                    break;

                case "disconnect":
                    surface.Disconnect(Log);
                    break;

                case "fullscreen":
                    // 全屏 = 主控算好整块屏幕矩形下发，宿主只负责摆窗口（S2 再补置顶与键盘接管）
                    surface.SetWindowBounds(cmd.X, cmd.Y, cmd.Cx, cmd.Cy, true);
                    Log($"[cmd] fullscreen={cmd.Value} {cmd.Cx}x{cmd.Cy} @({cmd.X},{cmd.Y})");
                    break;

                case "mute":
                    // 由宿主施加到**自己的**音频会话：一通道一进程，一份会话，
                    // 静这一路不会影响另一路（进程内形态做不到这点）。
                    if (ProcessAudioMute.SetOwnMute(cmd.Value, out var muteError, s_channelId))
                    {
                        s_ownMutedApplied = cmd.Value;
                        Log($"[cmd] 本通道音频已{(cmd.Value ? "静音" : "取消静音")}");
                    }
                    else
                    {
                        Log($"[cmd] 静音失败：{muteError}");
                    }

                    break;

                case "shutdown":
                    return false;

                // 纹理模式的定向输入。日志只记投递故障，不记录按键或输入文本。
                case "pointer":
                    surface.SendPointer(
                        cmd.Action ?? "move",
                        cmd.Button,
                        cmd.X / 10000.0,
                        cmd.Y / 10000.0,
                        cmd.Delta,
                        cmd.Action == "down" ? Log : null);
                    break;

                case "key":
                    surface.SendKey(cmd.Vk, cmd.Scan, cmd.Down, cmd.Modifiers, Log);
                    break;

                case "text":
                    surface.SendText(cmd.Text ?? string.Empty, null);
                    break;

                default:
                    FailureLog.Write("rdp-host.unknown-command", correlation: s_channelId, level: FailureLog.Level.Warning);
                    Log("[cmd] 收到未知指令。");
                    break;
            }
        }

        return true;
    }

    private static void SendEvent(string kind, string? value = null, string? text = null,
        long hostHwnd = 0, long controlHwnd = 0, long captureHwnd = 0, string? presentation = null)
    {
        if (!s_ipcOnline) return;

        try
        {
            var payload = MstscaxHostIpc.Write(new MstscaxHostIpc.Event
            {
                Kind = kind,
                Value = value,
                Text = text,
                HostHwnd = hostHwnd,
                ControlHwnd = controlHwnd,
                CaptureHwnd = captureHwnd,
                Presentation = presentation,
            });

            lock (s_pipeLock)
            {
                if (s_ipcOnline) s_pipeOut?.WriteLine(payload);
            }
        }
        catch (AgentFrameReadException error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.rdp-host-main.send-event.d2f06684", handledRoute: true);
            MstscaxHostIpc.ReportFrameFailure("rdp-host.write-event", error, s_channelId);
        }
        catch (Exception ex)
        {
            if (!s_closingIpc)
            {
                FailureLog.Write("rdp-host.send-ipc", ex, s_channelId);
                CloseIpc();
                PostIpcMessage(HostNative.WmQuit, "rdp-host.post-pipe-write-failed");
            }
        }
    }

    private static string Wire(MstscaxSurfaceState state) => state switch
    {
        MstscaxSurfaceState.Hosting => "hosting",
        MstscaxSurfaceState.Connecting => "connecting",
        MstscaxSurfaceState.Connected => "connected",
        MstscaxSurfaceState.Disconnected => "disconnected",
        MstscaxSurfaceState.Failed => "failed",
        _ => "idle",
    };

    private static void CloseIpc()
    {
        s_closingIpc = true;
        s_ipcOnline = false;
        var pipe = Interlocked.Exchange(ref s_pipe, null);
        try { pipe?.Dispose(); }
        catch (Exception error) { FailureLog.Write("rdp-host.close-pipe", error, s_channelId); }
        lock (s_pipeLock)
        {
            var writer = s_pipeOut;
            s_pipeOut = null;
            try { writer?.Dispose(); }
            catch (ObjectDisposedException) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.rdp-host-main.close-ipc.16d5388c", handledRoute: true);
            }
            catch (Exception error) { FailureLog.Write("rdp-host.close-pipe-writer", error, s_channelId); }
        }
    }

    private static void Log(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss.fff}] {message}";
        lock (s_logLock)
        {
            try
            {
                if (s_logPath is not { } path) return;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
                s_logFailure.End(recovered: true);
                FailureLog.FlushPending(waitForWriter: false);
            }
            catch (Exception ex)
            {
                FailureLog.WriteEmergencyBusinessLine(line, reportLastResort: false);
                s_logFailure.Report(ex, s_channelId);
            }
        }
        try { Console.WriteLine(line); }
        catch (Exception error) { FailureLog.Write("rdp-host.write-console", error, s_channelId); }
    }

    /// <summary>
    /// 消息泵所需的 Win32 声明。
    ///
    /// <para><c>NativeMethods</c> 里那套（<c>PeekMessageW</c> / <c>TranslateMessage</c> /
    /// <c>DispatchMessageW</c> / <c>MSG</c>）已随代理宿主一并删除 —— 代理是纯后台进程，
    /// 不开窗也不收消息。宿主进程反过来必须要消息泵，故就近声明，不去动那个共享文件。</para>
    /// </summary>
    private static class HostNative
    {
        public const uint WmTimer = 0x0113;
        public const uint WmQuit = 0x0012;

        /// <summary>GWLP_HWNDPARENT：顶层窗口下即为 owner 窗口。</summary>
        public const int GwlpParent = -8;

        /// <summary>GWL_STYLE。</summary>
        public const int GwlStyle = -16;

        public const long WsChild = 0x40000000L;

        public const uint SwpNoSize = 0x0001;
        public const uint SwpNoMove = 0x0002;
        public const uint SwpNoZOrder = 0x0004;
        public const uint SwpNoActivate = 0x0010;
        public const uint SwpNoOwnerZOrder = 0x0200;

        [StructLayout(LayoutKind.Sequential)]
        public struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public NativeMethods.POINT pt;
        }

        [DllImport("user32.dll", SetLastError = true)]
        public static extern int GetMessageW(out MSG msg, IntPtr hwnd, uint filterMin, uint filterMax);

        [DllImport("user32.dll")]
        public static extern bool TranslateMessage(ref MSG msg);

        [DllImport("user32.dll")]
        public static extern IntPtr DispatchMessageW(ref MSG msg);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetTimer(IntPtr hwnd, IntPtr id, int elapse, IntPtr proc);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool KillTimer(IntPtr hwnd, IntPtr id);

        [DllImport("user32.dll")]
        public static extern bool GetCursorPos(out NativeMethods.POINT pt);

        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool PostThreadMessageW(uint threadId, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowLongPtrW(IntPtr hwnd, int index, IntPtr value);

        [DllImport("user32.dll")]
        public static extern bool ClientToScreen(IntPtr hwnd, ref NativeMethods.POINT point);

        [DllImport("user32.dll")]
        public static extern IntPtr GetWindowLongPtrW(IntPtr hwnd, int index);
    }
}
