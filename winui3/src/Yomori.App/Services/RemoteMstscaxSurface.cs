// -*- coding: utf-8 -*-
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Yomori.Services;

/// <summary>
/// 主控侧的通道画面代理：ActiveX 控件跑在独立的宿主进程里（<c>Yomori.exe --rdp-host</c>），
/// 本类只负责「拉起宿主 + 管道握手 + 指令转发 + 状态回传」。
///
/// <para><b>与 <see cref="MstscaxSurface"/> 的差别：</b>本类不持有任何用于父子关系的窗口句柄。
/// 宿主窗口是它自己的顶层窗口，主控只按屏幕坐标下发位置 —— 跨进程 <c>SetParent</c>
/// 会把两个进程的 GUI 线程并进同一输入队列，主控 UI 一卡画面就跟着冻，等于白隔离。</para>
///
/// <para><b>线程纪律：</b>管道读写全部在后台线程完成。<see cref="SetWindowBounds"/> 由 UI 线程调用，
/// 内部只做「入队 + 异步写」，绝不阻塞界面（UI 线程不得等待自己排的队）。</para>
/// </summary>
public sealed class RemoteMstscaxSurface : IMstscaxSurface, IDisposable
{
    /// <summary>宿主从启动到管道握手完成的等待上限。</summary>
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);

    /// <summary>发出 shutdown 后等宿主自行退出的上限，超时直接终止。</summary>
    private static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(3);

    private readonly string _channelId;
    private readonly FailureLog.RepeatedStatus _pipePointer = new("mstscax-input.pipe-pointer");
    private readonly FailureLog.RepeatedStatus _pipeKey = new("mstscax-input.pipe-key");
    private readonly FailureLog.RepeatedStatus _pipeText = new("mstscax-input.pipe-text");

    /// <summary>是否纹理模式（宿主以无边框顶层 + DWM 隐身运行，画面由主控 WGC 取走）。</summary>
    private readonly bool _capture;

    private readonly object _writeLock = new();
    private readonly object _stateLock = new();

    private Action<string>? _log;
    private NamedPipeServerStream? _pipe;
    private StreamWriter? _writer;
    private Process? _process;
    private IntPtr _mainHwnd;
    private IntPtr _hostHwnd;
    private IntPtr _controlHwnd;
    private IntPtr _captureHwnd;
    private MstscaxSurfaceState _state = MstscaxSurfaceState.Idle;
    private bool _loginComplete;
    private (int X, int Y, int Cx, int Cy, bool Visible)? _lastBounds;
    private MstscaxConnectOptions? _options;
    private volatile bool _disposed;
    private int? _hostPid;
    private int _reportedExit;

    public RemoteMstscaxSurface(string channelId) : this(channelId, capture: false)
    {
    }

    public RemoteMstscaxSurface(string channelId, bool capture)
    {
        _channelId = channelId;
        _capture = capture;
    }

    public IntPtr HostHwnd => _hostHwnd;

    public IntPtr ControlHwnd => _controlHwnd;

    /// <summary>纹理模式下宿主上报的捕获目标顶层窗口；其他模式为零。</summary>
    public IntPtr CaptureHwnd => _captureHwnd;

    public bool IsCapturePresentation => _capture;

    public MstscaxSurfaceState State
    {
        get { lock (_stateLock) { return _state; } }
    }

    public bool IsLoginComplete
    {
        get { lock (_stateLock) { return _state == MstscaxSurfaceState.Connected && _loginComplete; } }
    }

    public string LastError { get; private set; } = string.Empty;

    public bool InputEnabled { get; private set; } = true;

    public int DesktopWidth => _options?.DesktopWidth ?? 0;

    public int DesktopHeight => _options?.DesktopHeight ?? 0;

    public event Action? Connected;

    public event Action? LoginCompleted;

    public event Action<string>? Disconnected;

    public bool CreateHost(int width, int height, IntPtr belowHwnd, Action<string>? log)
    {
        _log = log;
        _mainHwnd = belowHwnd;
        var started = Stopwatch.GetTimestamp();
        var stage = "mstscax-host.create-pipe";

        try
        {
            // 先建服务端再拉子进程，每次使用独立管道名，避免并发/旧宿主残留引发 ERROR_PIPE_BUSY
            _pipe = MstscaxHostIpc.CreateServer(_channelId, out var pipeName);
            if (!StartHostProcess(pipeName))
            {
                CloseTransport();
                return false;
            }

            stage = "mstscax-host.wait-pipe";
            using var connectionCancellation = new CancellationTokenSource();
            var wait = _pipe.WaitForConnectionAsync(connectionCancellation.Token);
            // 分段等待：宿主可能在握手前就退出（例如 DWM 隐身失败、配置缺凭据、单实例冲突）。
            // 这时立刻报出退出码，比干等 15 秒再说「握手超时」有用得多 ——
            // 用户要的是「这一路为什么失败」以及重试入口。
            while (!wait.Wait(TimeSpan.FromMilliseconds(250)))
            {
                if (_process is { HasExited: true })
                {
                    var code = TryReadExitCode();
                    FailureLog.Write("mstscax-host.exit-before-handshake", correlation: _channelId, code: code, observations: _hostPid);
                    Fail($"通道宿主在握手前退出（exit={code?.ToString() ?? "?"}）。详见日志 rdp-host-{_channelId}.log。");
                    connectionCancellation.Cancel();
                    CleanupFailedStart();
                    return false;
                }

                if (Stopwatch.GetElapsedTime(started) >= HandshakeTimeout)
                {
                    FailureLog.Write("mstscax-host.handshake-timeout", correlation: _channelId, code: _hostPid,
                        elapsedMs: (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                    Fail($"宿主进程未在 {HandshakeTimeout.TotalSeconds:F0} 秒内完成管道握手。");
                    connectionCancellation.Cancel();
                    CleanupFailedStart();
                    return false;
                }
            }

            _writer = new StreamWriter(_pipe, new UTF8Encoding(false)) { AutoFlush = true };

            // 第一条必须是 ready，拿宿主/控件句柄（诊断用）
            stage = "mstscax-host.read-ready";
            var reader = new AgentFrameReader(_pipe);
            using var readyDeadline = new CancellationTokenSource(HandshakeTimeout);
            string? first;
            try { first = reader.ReadLineAsync(readyDeadline.Token).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) when (readyDeadline.IsCancellationRequested)
            {
                FailureLog.Write("mstscax-host.ready-timeout", correlation: _channelId, code: _hostPid,
                    elapsedMs: (long)HandshakeTimeout.TotalMilliseconds);
                Fail("等待宿主上报 ready 超时。");
                CleanupFailedStart();
                return false;
            }
            if (first is null)
            {
                FailureLog.Write("mstscax-host.ready-missing", correlation: _channelId,
                    code: TryReadExitCode(), observations: _hostPid);
                Fail("宿主未上报 ready。");
                CleanupFailedStart();
                return false;
            }

            var ready = MstscaxHostIpc.ReadReady(first, _capture, _channelId, _hostPid);
            if (ready is null)
            {
                Fail("宿主就绪报文无效或缺少必需的窗口句柄。");
                CleanupFailedStart();
                return false;
            }

            _hostHwnd = new IntPtr(ready.HostHwnd);
            _controlHwnd = new IntPtr(ready.ControlHwnd);
            _captureHwnd = new IntPtr(ready.CaptureHwnd);
            FailureLog.Write("mstscax-host.ready", correlation: _channelId, code: _hostPid,
                level: FailureLog.Level.Info, elapsedMs: (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            Report($"[mstscax-host] 宿主就绪 pid={_hostPid} host=0x{ready.HostHwnd:X} " +
                   $"control=0x{ready.ControlHwnd:X} capture=0x{ready.CaptureHwnd:X} presentation={ready.Presentation ?? "?"}");

            lock (_stateLock) { _state = MstscaxSurfaceState.Hosting; }

            // 不再事后 reparent：宿主窗口在创建时就以主控窗口为父窗口（见 RdpHostMain）。
            // mstscax 建好连接之后再被搬父窗口会直接黑屏，这跟它拒绝离开主窗口做 OLE 激活是同一类脾气。

            _ = Task.Run(() => ReadLoop(reader));
            return true;
        }
        catch (AgentFrameReadException error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.remote-mstscax-surface.create-host.03f05bfb", handledRoute: true);
            MstscaxHostIpc.ReportFrameFailure(stage, error, _channelId, _hostPid);
            Fail("宿主就绪报文读取不完整或编码无效。");
            CleanupFailedStart();
            return false;
        }
        catch (Exception ex)
        {
            FailureLog.Write(stage, ex, _channelId, _hostPid);
            Fail($"拉起宿主失败：{ex.GetType().Name}: {ex.Message}");
            CleanupFailedStart();
            return false;
        }
    }

    public bool Configure(MstscaxConnectOptions options, Action<string>? log)
    {
        // 连接参数由宿主自行从 config.json 与凭据管理器读取；
        // 主控只记住一份用于界面展示（分辨率等）。
        _options = options;
        return true;
    }

    public bool Connect(Action<string>? log)
    {
        lock (_stateLock)
        {
            _state = MstscaxSurfaceState.Connecting;
            _loginComplete = false;
        }

        if (!Send(new MstscaxHostIpc.Command { Kind = "connect" }))
        {
            Fail("宿主连接已断开，无法发起连接。");
            return false;
        }

        return true;
    }

    /// <summary>状态由宿主主动上报，这里不做轮询。</summary>
    public void Poll(Action<string>? log)
    {
    }

    public void Disconnect(Action<string>? log)
    {
        Send(new MstscaxHostIpc.Command { Kind = "disconnect" });
        lock (_stateLock)
        {
            if (_state is MstscaxSurfaceState.Connected or MstscaxSurfaceState.Connecting)
            {
                _state = MstscaxSurfaceState.Disconnected;
            }
        }

        NotifyDisconnected("主动断开");
    }

    public void CloseSession(Action<string>? log)
    {
        Dispose();
    }

    public bool SetInputEnabled(bool enabled, Action<string>? log)
    {
        if (!Send(new MstscaxHostIpc.Command { Kind = "input", Value = enabled }))
        {
            return false;
        }

        InputEnabled = enabled;
        Report($"[mstscax-host] 画面输入已{(enabled ? "解锁" : "锁定")}（宿主）");
        return true;
    }

    public void SetWindowBounds(int x, int y, int width, int height, bool visible)
    {
        // 纹理模式的宿主是隐身的固定顶层窗口：位置/尺寸与会话无关，更不能因为
        // 「页面不可见」去隐藏它 —— 一隐藏 WGC 就断流。
        if (_capture) return;

        // 只下发「锚点相对主控客户区」的矩形，屏幕坐标由窗口管理器按父子关系自动维护。
        //
        // 去重是必须的：WinUI 的布局事件比实际变化多得多（实测同一矩形连发 8 次，
        // 间隔 60–150 ms），每次都写管道纯属浪费。
        var key = (X: x, Y: y, Cx: width, Cy: height, Visible: visible);
        if (_lastBounds == key) return;
        _lastBounds = key;

        Send(new MstscaxHostIpc.Command
        {
            Kind = "bounds",
            X = x,
            Y = y,
            Cx = width,
            Cy = height,
            Value = visible,
        });
    }

    public void InvalidateBoundsCache()
    {
        _lastBounds = null;
    }

    /// <summary>弹窗期间的待恢复矩形。</summary>
    private (int X, int Y, int Cx, int Cy, bool Visible)? _dialogSuspendedBounds;

    public void SuspendForDialog()
    {
        // 纹理模式：宿主不上屏，对话框直接盖在 WinUI 纹理之上；
        // 这里绝不能 ShowWindow(SW_HIDE) —— 隐身宿主一隐藏，捕获链立刻断。
        if (_capture)
        {
            return;
        }

        // 连接中不藏窗口。
        //
        // mstscax 的 Connect 要求窗口保持可见（见 MstscaxSurface 的建窗注释），
        // 这时候藏起来会直接把连接打断，Poll 随后判 Failed，界面看起来就是
        // 「第一次点连接没画面，第二次点才行」—— 第二次走的是失效重建。
        // 而且连接中窗口本身是黑底，不藏也挡不住对话框上的内容。
        if (State is MstscaxSurfaceState.Connecting)
        {
            return;
        }

        _dialogSuspendedBounds = _lastBounds;
        _lastBounds = null;

        // 跨进程直接隐藏窗口，**同步生效**。
        //
        // 只走 IPC 是不够的：管道是异步的，对话框已经弹出来了，宿主还在处理消息，
        // 这几十毫秒里画面照样压在对话框上 —— 用户看到的就是「弹窗被画面盖了一下」。
        // ShowWindow 对另一个进程的窗口同样有效，调用返回时窗口已经不可见。
        if (_hostHwnd != IntPtr.Zero)
        {
            NativeMethods.ShowWindow(_hostHwnd, 0 /* SW_HIDE */);
        }

        // 同步通知宿主，让它内部状态与窗口实际可见性一致
        Send(new MstscaxHostIpc.Command
        {
            Kind = "bounds",
            Cx = 0,
            Cy = 0,
            Value = false,
        });
    }

    public void ResumeFromDialog()
    {
        if (_capture)
        {
            return;
        }

        var suspended = _dialogSuspendedBounds;
        _dialogSuspendedBounds = null;
        _lastBounds = null;

        if (suspended is not { Visible: true } bounds)
        {
            return;
        }

        // 先摆好位置再显示，同样是一次同步调用，不等 IPC
        if (_hostHwnd != IntPtr.Zero)
        {
            NativeMethods.SetWindowPos(_hostHwnd, IntPtr.Zero,
                bounds.X, bounds.Y, bounds.Cx, bounds.Cy,
                NativeMethods2.SwpNoZOrder | NativeMethods2.SwpNoActivate);
            NativeMethods.ShowWindow(_hostHwnd, NativeMethods.SwShowNoActivate);
        }

        SetWindowBounds(bounds.X, bounds.Y, bounds.Cx, bounds.Cy, true);
    }

    public void SampleFrame(Action<string>? log)
    {
        // 首帧判定已由宿主上报；抓帧本身会与控件渲染线程抢表面，不在主控侧做
    }

    public object? ReadProperty(string name) => null;

    /// <summary>
    /// 按通道静音：把指令交给宿主，由它施加到**自己的**音频会话
    /// （<c>GetAudioSessionControl(Guid.Empty)</c> 拿到的本进程会话）。
    ///
    /// <para>不在主控侧按 PID 枚举系统会话：那条路要跨进程匹配、受设备与权限影响，
    /// 实测枚举不到任何会话。宿主控制自己的音频是系统给的官方入口，也是这个架构下最自然的位置。</para>
    ///
    /// <para>返回值只表示「指令已发出」，真正的成败记录在宿主日志里。</para>
    /// </summary>
    public bool SetLocalMuted(bool muted, Action<string>? log)
    {
        if (!Send(new MstscaxHostIpc.Command { Kind = "mute", Value = muted }))
        {
            log?.Invoke("[mstscax-host] 宿主连接已断开，无法静音。");
            return false;
        }

        return true;
    }

    // ---------------- 定向输入（纹理模式） ----------------

    /// <summary>
    /// 把指针事件交给宿主，由它换算成控件客户区坐标并 PostMessage 给控件。
    ///
    /// <para>主控不做任何坐标猜算：归一化坐标与「捕获到的画面」一一对应，
    /// 换到控件坐标是宿主的事（它才知道控件客户区的真实尺寸）。</para>
    /// </summary>
    public bool SendPointer(string action, string? button, double normalizedX, double normalizedY, int delta,
        Action<string>? log)
    {
        if (!_capture) return false;

        return Send(new MstscaxHostIpc.Command
        {
            Kind = "pointer",
            Action = action,
            Button = button,
            Delta = delta,
            X = (int)Math.Round(Math.Clamp(normalizedX, 0, 1) * 10000),
            Y = (int)Math.Round(Math.Clamp(normalizedY, 0, 1) * 10000),
        });
    }

    public bool SendKey(int virtualKey, int scanCode, bool down, int modifiers, Action<string>? log)
    {
        return Send(new MstscaxHostIpc.Command
        {
            Kind = "key",
            Vk = virtualKey,
            Scan = scanCode,
            Down = down,
            Modifiers = modifiers,
        });
    }

    public bool SendText(string text, Action<string>? log)
    {
        if (!_capture || string.IsNullOrEmpty(text)) return false;

        return Send(new MstscaxHostIpc.Command { Kind = "text", Text = text });
    }

    public bool TryUpdateSessionDisplay(int width, int height, Action<string>? log)    {        if (!Send(new MstscaxHostIpc.Command
            {
                Kind = "updateDisplay",
                Cx = width,
                Cy = height,
            }))
        {
            return false;
        }

        if (_options is not null)
        {
            _options.DesktopWidth = width;
            _options.DesktopHeight = height;
        }

        return true;
    }

    public void Dispose()
    {
        if (_disposed) { return; }
        _disposed = true;

        // EOF also requests shutdown. When a write is already in progress, closing the transport
        // lets disposal proceed even if the host stopped reading commands.
        if (_writer is not null)
        {
            try
            {
                if (!Task.Run(() => Send(new MstscaxHostIpc.Command { Kind = "shutdown" })).Wait(250))
                    FailureLog.Write("mstscax-host.shutdown-write-timeout", correlation: _channelId, code: _hostPid, elapsedMs: 250);
            }
            catch (Exception error) { FailureLog.Write("mstscax-host.request-shutdown", error, _channelId, _hostPid); }
        }
        CloseTransport();

        // 等宿主自行退出；超时才动硬的（留给宿主清理控件与 GDI 对象的时间）
        try
        {
            if (_process is { HasExited: false })
            {
                if (!_process.WaitForExit((int)ShutdownGrace.TotalMilliseconds))
                {
                    FailureLog.Write("mstscax-host.shutdown-timeout", correlation: _channelId, code: _process.Id);
                    KillHostProcess();
                }
            }
            RecordHostExit(TryReadExitCode());
        }
        catch (Exception ex) { FailureLog.Write("mstscax-host.wait-shutdown", ex, _channelId); }

        try { _process?.Dispose(); }
        catch (Exception ex) { FailureLog.Write("mstscax-host.dispose-process", ex, _channelId); }
        _process = null;
        _pipePointer.End();
        _pipeKey.End();
        _pipeText.End();
        _hostHwnd = IntPtr.Zero;
        _controlHwnd = IntPtr.Zero;
        _captureHwnd = IntPtr.Zero;

        lock (_stateLock) { _state = MstscaxSurfaceState.Idle; }
    }

    /// <summary>
    /// 把宿主窗口挂成主控窗口的子窗口（跨进程 <c>SetParent</c>）。
    ///
    /// <para><b>为什么最终采用它：</b>独立顶层窗口虽然不共享输入队列，但代价是
    /// 「画面浮在程序之上」—— z 序要自己抢、拖动要自己跟、最小化要自己同步，
    /// 而且 XAML 永远盖不住它。这些代价加起来比输入队列耦合更贵，
    /// 而崩溃隔离并不受 <c>SetParent</c> 影响（进程仍旧分开）。</para>
    ///
    /// <para>顺序：先收样式再挂父窗口 —— 挂上去之后窗口立即按父坐标系重排，
    /// 此时若仍是 <c>WS_POPUP</c> 会出现一帧错位。</para>
    /// </summary>
    private void AttachAsChildWindow()
    {
        // 纹理模式绝不能走这条路：它的 HostHwnd 是外层容器里的 ATL 子宿主，
        // 把它挂到主控窗口下会直接拆掉「容器 → ATL 子宿主」的层级（捕获与 cloak 全失效）。
        if (_capture)
        {
            _log?.Invoke("[mstscax-host] 纹理模式不挂父窗口，跳过 AttachAsChildWindow。");
            return;
        }

        if (_hostHwnd == IntPtr.Zero || _mainHwnd == IntPtr.Zero)
        {
            _log?.Invoke("[mstscax-host] 缺少窗口句柄，无法嵌入主控窗口。");
            return;
        }

        try
        {
            var style = NativeMethods2.GetWindowLongPtrW(_hostHwnd, NativeMethods2.GwlStyle).ToInt64();
            var newStyle = (style & ~NativeMethods2.WsPopup) | NativeMethods2.WsChild | NativeMethods2.WsVisible;

            NativeMethods2.SetParent(_hostHwnd, _mainHwnd);
            NativeMethods2.SetWindowLongPtrW(_hostHwnd, NativeMethods2.GwlStyle, new IntPtr(newStyle));
            NativeMethods2.SetWindowPos(_hostHwnd, IntPtr.Zero, 0, 0, 0, 0,
                NativeMethods2.SwpNoMove | NativeMethods2.SwpNoSize | NativeMethods2.SwpNoZOrder |
                NativeMethods2.SwpNoActivate | NativeMethods2.SwpFrameChanged);

            _log?.Invoke($"[mstscax-host] 已把宿主窗口 0x{_hostHwnd.ToInt64():X} 挂进主控窗口（跨进程子窗口）");
        }
        catch (Exception ex)
        {
            FailureLog.Write("mstscax-host.attach-child", ex, correlation: _channelId,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            _log?.Invoke($"[mstscax-host] 嵌入主控窗口失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>窗口样式相关的补声明（<c>NativeMethods</c> 里没有这几项）。</summary>
    private static class NativeMethods2
    {
        public const int GwlStyle = -16;
        public const long WsPopup = 0x80000000L;
        public const long WsChild = 0x40000000L;
        public const long WsVisible = 0x10000000L;

        public const uint SwpNoSize = 0x0001;
        public const uint SwpNoMove = 0x0002;
        public const uint SwpNoZOrder = 0x0004;
        public const uint SwpNoActivate = 0x0010;
        public const uint SwpFrameChanged = 0x0020;

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetParent(IntPtr child, IntPtr newParent);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowLongPtrW(IntPtr hwnd, int index, IntPtr value);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr GetWindowLongPtrW(IntPtr hwnd, int index);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter,
            int x, int y, int width, int height, uint flags);
    }

    // ---------------- 内部 ----------------

    private bool StartHostProcess(string pipeName)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe))
        {
            FailureLog.Write("mstscax-host.executable-unavailable", correlation: _channelId);
            Fail("取不到当前可执行文件路径，无法拉起宿主。");
            return false;
        }

        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        psi.ArgumentList.Add(RdpHostMain.SwitchName);
        psi.ArgumentList.Add(_channelId);
        psi.ArgumentList.Add(RdpHostMain.PipeSwitch);
        psi.ArgumentList.Add(pipeName);
        psi.ArgumentList.Add(RdpHostMain.ParentPidSwitch);
        psi.ArgumentList.Add(Environment.ProcessId.ToString());

        // 纹理模式：告诉宿主建「无边框顶层 + DWM 隐身」的窗口，而不是主控的子窗口。
        if (_capture)
        {
            psi.ArgumentList.Add(RdpHostMain.PresentationCaptureSwitch);
        }

        // 传主控窗口作为 owner：宿主据此建立 owner 关系，画面才会始终排主控之上
        // （纹理模式不设 owner —— 隐身宿主不需要 z 序关系，也不该抢前台）。
        if (!_capture && _mainHwnd != IntPtr.Zero)
        {
            psi.ArgumentList.Add(RdpHostMain.OwnerSwitch);
            psi.ArgumentList.Add(_mainHwnd.ToInt64().ToString());
        }

        try
        {
            _process = Process.Start(psi);
        }
        catch (Exception ex)
        {
            FailureLog.Write("mstscax-host.spawn", ex, _channelId);
            Fail($"Process.Start 失败：{ex.GetType().Name}: {ex.Message}");
            return false;
        }

        if (_process is null)
        {
            FailureLog.Write("mstscax-host.spawn-no-process", correlation: _channelId);
            Fail("Process.Start 返回空。");
            return false;
        }

        _hostPid = _process.Id;
        try
        {
            _process.Exited += OnHostExited;
            _process.EnableRaisingEvents = true;
        }
        catch (Exception error) { FailureLog.Write("mstscax-host.watch-process-exit", error, _channelId, _hostPid); }
        FailureLog.Write("mstscax-host.spawned", correlation: _channelId, code: _hostPid, level: FailureLog.Level.Info);
        Report($"[mstscax-host] 已拉起通道宿主 pid={_hostPid}（channel={_channelId}）");
        return true;
    }

    /// <summary>后台读宿主上报。管道断开即视为宿主已死。</summary>
    private async Task ReadLoop(AgentFrameReader reader)
    {
        try
        {
            while (!_disposed)
            {
                var line = await reader.ReadLineAsync(CancellationToken.None).ConfigureAwait(false);
                if (line is null) break;

                var evt = MstscaxHostIpc.Read<MstscaxHostIpc.Event>(line, "mstscax-host.parse-event", _channelId);
                if (evt is null)
                {
                    Report($"[mstscax-host] 无法解析报文，长度 {line.Length} 字符。");
                    continue;
                }

                switch (evt.Kind?.ToLowerInvariant())
                {
                    case "state":
                        ApplyState(evt.Value, evt.Text);
                        break;

                    case "logincomplete":
                        lock (_stateLock)
                        {
                            if (_state != MstscaxSurfaceState.Connected || _loginComplete) break;
                            _loginComplete = true;
                        }
                        Notify(LoginCompleted, "mstscax-host.notify-login-complete");
                        break;

                    case "log":
                        if (!string.IsNullOrEmpty(evt.Text)) Report(evt.Text);
                        break;

                    case "ready":
                        break;

                    default:
                        FailureLog.Write("mstscax-host.unknown-event", correlation: _channelId, level: FailureLog.Level.Warning);
                        Report("[mstscax-host] 收到未知事件。");
                        break;
                }
            }
        }
        catch (AgentFrameReadException error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.remote-mstscax-surface.read-loop.a2823850", handledRoute: true);
            if (!_disposed) MstscaxHostIpc.ReportFrameFailure("mstscax-host.read-event", error, _channelId, _hostPid);
        }
        catch (Exception ex)
        {
            if (!_disposed) FailureLog.Write("mstscax-host.pipe-read", ex, _channelId);
        }

        if (_disposed) return;
        CloseTransport();
        var exitCode = TryReadExitCode(waitMs: 500);
        RecordHostExit(exitCode);
        MstscaxSurfaceState previous;
        lock (_stateLock)
        {
            if (_disposed) return;
            previous = _state;
            _state = MstscaxSurfaceState.Failed;
            _loginComplete = false;
            if (previous != MstscaxSurfaceState.Failed || LastError.Length == 0)
                LastError = exitCode is { } code ? $"通道宿主已退出（退出码 {code}）。" : "通道宿主通信已断开。";
        }

        FailureLog.Write("mstscax-host.pipe-closed", correlation: _channelId, code: exitCode, observations: _hostPid);
        Report($"[mstscax-host] {LastError}");
        if (previous is not (MstscaxSurfaceState.Failed or MstscaxSurfaceState.Disconnected)) NotifyDisconnected(LastError);
    }

    private void ApplyState(string? value, string? reason)
    {
        MstscaxSurfaceState? nextState = value?.ToLowerInvariant() switch
        {
            "hosting" => MstscaxSurfaceState.Hosting,
            "connecting" => MstscaxSurfaceState.Connecting,
            "connected" => MstscaxSurfaceState.Connected,
            "disconnected" => MstscaxSurfaceState.Disconnected,
            "failed" => MstscaxSurfaceState.Failed,
            _ => null,
        };
        if (nextState is not { } next)
        {
            FailureLog.Write("mstscax-host.unknown-state", correlation: _channelId, code: _hostPid, level: FailureLog.Level.Warning);
            return;
        }

        MstscaxSurfaceState previous;
        lock (_stateLock)
        {
            if (_disposed) return;
            previous = _state;
            _state = next;
        }

        if (next == MstscaxSurfaceState.Failed && !string.IsNullOrEmpty(reason))
        {
            LastError = reason;
        }

        if (next == previous) return;

        if (next == MstscaxSurfaceState.Failed)
            FailureLog.Write("mstscax-host.surface-failed", correlation: _channelId, code: _hostPid);

        if (next == MstscaxSurfaceState.Connected)
        {
            Notify(Connected, "mstscax-host.notify-connected");
        }
        else if (next is MstscaxSurfaceState.Disconnected or MstscaxSurfaceState.Failed)
        {
            NotifyDisconnected(reason ?? next.ToString());
        }
    }

    private bool Send(MstscaxHostIpc.Command command)
    {
        var input = command.Kind switch
        {
            "pointer" => _pipePointer, "key" => _pipeKey, "text" => _pipeText, _ => null,
        };

        try
        {
            lock (_writeLock)
            {
                if (_writer is not { } writer)
                {
                    input?.Observe(-1, _channelId);
                    return false;
                }
                writer.WriteLine(MstscaxHostIpc.Write(command));
                input?.Observe(0, _channelId);
            }

            return true;
        }
        catch (AgentFrameReadException error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.remote-mstscax-surface.send.e964218e", handledRoute: true);
            MstscaxHostIpc.ReportFrameFailure("mstscax-host.write-command", error, _channelId, _hostPid);
            return false;
        }
        catch (Exception ex)
        {
            if (input is not null)
            {
                input.Observe(ex.HResult == 0 ? -1 : ex.HResult, _channelId);
                return false;
            }
            FailureLog.Write("mstscax-host.pipe-write", ex, _channelId);
            Report($"[mstscax-host] 写管道失败：{ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private void CloseTransport()
    {
        // Every command is flushed on write. Closing the pipe first releases any pending I/O.
        var writer = Interlocked.Exchange(ref _writer, null);
        var pipe = Interlocked.Exchange(ref _pipe, null);
        try { pipe?.Dispose(); }
        catch (Exception error) { FailureLog.Write("mstscax-host.close-pipe", error, _channelId, _hostPid); }
        if (writer is null) return;
        lock (_writeLock)
        {
            try { writer.Dispose(); }
            catch (ObjectDisposedException) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.remote-mstscax-surface.close-transport.d0219a59", handledRoute: true);
            }
            catch (Exception error) { FailureLog.Write("mstscax-host.close-writer", error, _channelId, _hostPid); }
        }
    }

    private void CleanupFailedStart()
    {
        CloseTransport();
        RecordHostExit(TryReadExitCode());
        KillHostProcess();
        try { _process?.Dispose(); }
        catch (Exception error) { FailureLog.Write("mstscax-host.dispose-process", error, _channelId, _hostPid); }
        _process = null;
    }

    private void Fail(string reason)
    {
        LastError = reason;
        lock (_stateLock) { _state = MstscaxSurfaceState.Failed; }
        Report($"[mstscax-host] 失败：{reason}");
    }

    private void Report(string message)
    {
        try { _log?.Invoke(message); }
        catch (Exception error) { FailureLog.Write("mstscax-host.notify-log", error, _channelId, _hostPid); }
    }

    private void Notify(Action? handlers, string operation)
    {
        if (handlers is null) return;
        foreach (Action handler in handlers.GetInvocationList())
        {
            try { handler(); }
            catch (Exception error) { FailureLog.Write(operation, error, _channelId, _hostPid); }
        }
    }

    private void NotifyDisconnected(string reason)
    {
        if (Disconnected is not { } handlers) return;
        foreach (Action<string> handler in handlers.GetInvocationList())
        {
            try { handler(reason); }
            catch (Exception error) { FailureLog.Write("mstscax-host.notify-disconnected", error, _channelId, _hostPid); }
        }
    }

    private int? TryReadExitCode(int waitMs = 0)
    {
        try
        {
            return _process is { } process && (process.HasExited || (waitMs > 0 && process.WaitForExit(waitMs)))
                ? process.ExitCode : null;
        }
        catch (Exception ex)
        {
            if (!_disposed) FailureLog.Write("mstscax-host.exit-code", ex, _channelId, _hostPid);
            return null;
        }
    }

    private void RecordHostExit(int? exitCode)
    {
        if (exitCode is not { } code || Interlocked.Exchange(ref _reportedExit, 1) != 0) return;
        FailureLog.Write("mstscax-host.process-exit", correlation: _channelId, code: code, observations: _hostPid,
            level: code == 0 ? FailureLog.Level.Info : FailureLog.Level.Error);
    }

    private void OnHostExited(object? sender, EventArgs args)
    {
        if (sender is not Process process) return;
        try { RecordHostExit(process.ExitCode); }
        catch (Exception error) when (error is InvalidOperationException && _disposed) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.remote-mstscax-surface.on-host-exited.967f24b1", handledRoute: true);
        }
        catch (Exception error) { FailureLog.Write("mstscax-host.observe-process-exit", error, _channelId, _hostPid); }
    }

    private void KillHostProcess()
    {
        try
        {
            if (_process is { HasExited: false })
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) { FailureLog.Write("mstscax-host.kill", ex, _channelId); }
    }
}
