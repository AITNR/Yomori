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
    private bool _disposed;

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

        try
        {
            // 先建服务端再拉子进程，每次使用独立管道名，避免并发/旧宿主残留引发 ERROR_PIPE_BUSY
            _pipe = MstscaxHostIpc.CreateServer(_channelId, out var pipeName);
            var wait = _pipe.WaitForConnectionAsync();

            if (!StartHostProcess(pipeName))
            {
                _pipe.Dispose();
                _pipe = null;
                return false;
            }

            // 分段等待：宿主可能在握手前就退出（例如 DWM 隐身失败、配置缺凭据、单实例冲突）。
            // 这时立刻报出退出码，比干等 15 秒再说「握手超时」有用得多 ——
            // 用户要的是「这一路为什么失败」以及重试入口。
            var deadline = DateTime.UtcNow + HandshakeTimeout;
            while (!wait.Wait(TimeSpan.FromMilliseconds(250)))
            {
                if (_process is { HasExited: true })
                {
                    var code = TryReadExitCode();
                    Fail($"通道宿主在握手前退出（exit={code}）。详见日志 rdp-host-{_channelId}.log。");
                    try { _pipe?.Dispose(); } catch { }
                    _pipe = null;
                    KillHostProcess();
                    return false;
                }

                if (DateTime.UtcNow >= deadline)
                {
                    Fail($"宿主进程未在 {HandshakeTimeout.TotalSeconds:F0} 秒内完成管道握手。");
                    try { _pipe?.Dispose(); } catch { }
                    _pipe = null;
                    KillHostProcess();
                    return false;
                }
            }

            _writer = new StreamWriter(_pipe, new UTF8Encoding(false)) { AutoFlush = true };

            // 第一条必须是 ready，拿宿主/控件句柄（诊断用）
            var first = ReadLineSync(_pipe, HandshakeTimeout);
            if (first is null)
            {
                Fail("宿主未上报 ready。");
                try { _writer?.Dispose(); } catch { }
                try { _pipe?.Dispose(); } catch { }
                _writer = null;
                _pipe = null;
                KillHostProcess();
                return false;
            }

            var ready = MstscaxHostIpc.Read<MstscaxHostIpc.Event>(first);
            if (ready is not null && string.Equals(ready.Kind, "ready", StringComparison.OrdinalIgnoreCase))
            {
                _hostHwnd = new IntPtr(ready.HostHwnd);
                _controlHwnd = new IntPtr(ready.ControlHwnd);
                if (ready.CaptureHwnd != 0)
                {
                    _captureHwnd = new IntPtr(ready.CaptureHwnd);
                }

                _log?.Invoke($"[mstscax-host] 宿主就绪 pid={_process?.Id} host=0x{ready.HostHwnd:X} " +
                             $"control=0x{ready.ControlHwnd:X} capture=0x{ready.CaptureHwnd:X} " +
                             $"presentation={ready.Presentation ?? "?"}");

                // 接线校验：纹理模式必须真的拿到可捕获的顶层句柄，否则后面只会得到一片黑。
                if (_capture && _captureHwnd == IntPtr.Zero)
                {
                    Fail("宿主以纹理模式启动，但没有上报可捕获的顶层窗口句柄。");
                    KillHostProcess();
                    return false;
                }
            }
            else
            {
                _log?.Invoke($"[mstscax-host] 首条报文不是 ready：{first}");
            }

            lock (_stateLock) { _state = MstscaxSurfaceState.Hosting; }

            // 不再事后 reparent：宿主窗口在创建时就以主控窗口为父窗口（见 RdpHostMain）。
            // mstscax 建好连接之后再被搬父窗口会直接黑屏，这跟它拒绝离开主窗口做 OLE 激活是同一类脾气。

            var reader = new StreamReader(_pipe, Encoding.UTF8);
            _ = Task.Run(() => ReadLoop(reader));
            return true;
        }
        catch (Exception ex)
        {
            Fail($"拉起宿主失败：{ex.GetType().Name}: {ex.Message}");
            try { _writer?.Dispose(); } catch { }
            try { _pipe?.Dispose(); } catch { }
            _writer = null;
            _pipe = null;
            KillHostProcess();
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

        Disconnected?.Invoke("主动断开");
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
        _log?.Invoke($"[mstscax-host] 画面输入已{(enabled ? "解锁" : "锁定")}（宿主）");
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

        Send(new MstscaxHostIpc.Command { Kind = "shutdown" });

        try { _writer?.Flush(); } catch { }
        try { _pipe?.Dispose(); } catch { }

        // 等宿主自行退出；超时才动硬的（留给宿主清理控件与 GDI 对象的时间）
        try
        {
            if (_process is { HasExited: false })
            {
                if (!_process.WaitForExit((int)ShutdownGrace.TotalMilliseconds))
                {
                    KillHostProcess();
                }
            }
        }
        catch { }

        try { _process?.Dispose(); } catch { }
        _process = null;
        _writer = null;
        _pipe = null;
        _hostHwnd = IntPtr.Zero;
        _controlHwnd = IntPtr.Zero;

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
            Fail($"Process.Start 失败：{ex.GetType().Name}: {ex.Message}");
            return false;
        }

        if (_process is null)
        {
            Fail("Process.Start 返回空。");
            return false;
        }

        _log?.Invoke($"[mstscax-host] 已拉起通道宿主 pid={_process.Id}（channel={_channelId}）");
        return true;
    }

    /// <summary>后台读宿主上报。管道断开即视为宿主已死。</summary>
    private void ReadLoop(StreamReader reader)
    {
        try
        {
            while (true)
            {
                var line = reader.ReadLine();
                if (line is null) break;

                var evt = MstscaxHostIpc.Read<MstscaxHostIpc.Event>(line);
                if (evt is null)
                {
                    _log?.Invoke($"[mstscax-host] 无法解析的报文：{line}");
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
                        LoginCompleted?.Invoke();
                        break;

                    case "log":
                        if (!string.IsNullOrEmpty(evt.Text)) _log?.Invoke(evt.Text);
                        break;

                    case "ready":
                        break;

                    default:
                        _log?.Invoke($"[mstscax-host] 未知事件：{evt.Kind}");
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[mstscax-host] 读循环异常：{ex.GetType().Name}: {ex.Message}");
        }

        // 宿主已消失（崩溃或正常退出）：把状态落到 Failed，页面据此显示重连入口
        var wasLive = false;
        lock (_stateLock)
        {
            wasLive = _state is MstscaxSurfaceState.Connecting or MstscaxSurfaceState.Connected;
            if (wasLive)
            {
                _state = MstscaxSurfaceState.Failed;
                LastError = "通道宿主已退出（可能崩溃）。";
            }
        }

        if (wasLive)
        {
            _log?.Invoke("[mstscax-host] 宿主进程已退出，该通道画面不可用。");
            Disconnected?.Invoke(LastError);
        }
    }

    private void ApplyState(string? value, string? reason)
    {
        var next = value?.ToLowerInvariant() switch
        {
            "hosting" => MstscaxSurfaceState.Hosting,
            "connecting" => MstscaxSurfaceState.Connecting,
            "connected" => MstscaxSurfaceState.Connected,
            "disconnected" => MstscaxSurfaceState.Disconnected,
            "failed" => MstscaxSurfaceState.Failed,
            _ => _state,
        };

        MstscaxSurfaceState previous;
        lock (_stateLock)
        {
            previous = _state;
            _state = next;
        }

        if (next == MstscaxSurfaceState.Failed && !string.IsNullOrEmpty(reason))
        {
            LastError = reason;
        }

        if (next == previous) return;

        if (next == MstscaxSurfaceState.Connected)
        {
            Connected?.Invoke();
        }
        else if (next is MstscaxSurfaceState.Disconnected or MstscaxSurfaceState.Failed)
        {
            Disconnected?.Invoke(reason ?? next.ToString());
        }
    }

    private bool Send(MstscaxHostIpc.Command command)
    {
        if (_writer is null) return false;

        try
        {
            var payload = MstscaxHostIpc.Write(command);
            lock (_writeLock)
            {
                _writer.WriteLine(payload);
            }

            return true;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[mstscax-host] 写管道失败：{ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static string? ReadLineSync(Stream stream, TimeSpan timeout)
    {
        var task = Task.Run(() =>
        {
            var buffer = new StringBuilder();
            while (true)
            {
                var b = stream.ReadByte();
                if (b < 0) return buffer.Length > 0 ? buffer.ToString() : null;
                if (b == '\n') return buffer.ToString().TrimEnd('\r');
                buffer.Append((char)b);
            }
        });

        return task.Wait(timeout) ? task.Result : null;
    }

    private void Fail(string reason)
    {
        LastError = reason;
        lock (_stateLock) { _state = MstscaxSurfaceState.Failed; }
        _log?.Invoke($"[mstscax-host] 失败：{reason}");
    }

    private string TryReadExitCode()
    {
        try
        {
            return _process is { HasExited: true } ? _process.ExitCode.ToString() : "?";
        }
        catch
        {
            return "?";
        }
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
        catch { }
    }
}
