using System.Diagnostics;
using System.Runtime.InteropServices;
using Yomori.Services;

namespace Yomori.Backend.Windows;

// Own the HWND, tray registration and release on the same STA. Losing Explorer
// must never cancel an accepted batch or make the control pipe unavailable.
public sealed class WorkspaceTray : IDisposable
{
    private readonly Thread _thread;
    private readonly ManualResetEvent _stop = new(false);
    private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<bool> Ready => _ready.Task;
    private volatile bool _available;
    public bool Available => _available;
    private readonly AutoResetEvent _pending = new(false);
    private readonly System.Collections.Concurrent.ConcurrentQueue<(string Batch, string Title)> _notices = new();
    public void Post(string batch, string title)
    {
        if (!Available || _notices.Count >= NotificationCenter.MaxItems)
        {
            FailureLog.Write("workspace.tray-notify-unavailable", correlation: batch, localOnly: true);
            return;
        }
        _notices.Enqueue((batch, title));
        _pending.Set();
    }

    public WorkspaceTray(Guid id, Func<(string Status, Func<bool>? Stop)> readMenu, Func<bool> exitWhenIdle,
        Func<Func<Guid?>?>? readStartReview = null)
    {
        _thread = new Thread(() => Run(id, readMenu, exitWhenIdle, readStartReview)) { Name = "Workspace tray", IsBackground = true };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }
    private void Run(Guid id, Func<(string Status, Func<bool>? Stop)> readMenu, Func<bool> exitWhenIdle,
        Func<Func<Guid?>?>? readStartReview)
    {
        try
        {
            var app = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
            const string title = "Yomori · 后台运行中";
            (string Status, Action? Stop) ReadControls()
            {
                try
                {
                    var (status, stop) = readMenu();
                    if (stop == null) return (status, null);
                    return (status, () =>
                    {
                        if (_stop.WaitOne(0)) return;
                        try
                        {
                            if (stop()) return;
                        }
                        catch (Exception e) { FailureLog.Write("workspace.tray-stop", e, localOnly: true); }
                        MessageBoxW(0, "未能确认停止请求。请重新打开菜单或在主界面核对当前批次。", title, 0x30);
                    });
                }
                catch (Exception e)
                {
                    FailureLog.Write("workspace.tray-status", e, localOnly: true);
                    return ("无法读取批次状态", null);
                }
            }
            using var tray = new TrayIcon(Path.Combine(app, "assets", "icon.ico"))
            {
                WorkspaceMenu = true, WorkspaceControls = ReadControls, WorkspaceStartReview = ReadStartReview, Tip = title
            };
            Action? ReadStartReview()
            {
                try
                {
                    var review = readStartReview?.Invoke();
                    if (review == null) return null;
                    return () =>
                    {
                        if (_stop.WaitOne(0)) return;
                        try
                        {
                            if (review() is Guid epoch && epoch != Guid.Empty)
                            {
                                Open(null, epoch);
                                return;
                            }
                        }
                        catch (Exception e) { FailureLog.Write("workspace.tray-review", e, localOnly: true); }
                        MessageBoxW(0, "后台状态已变化，请重新打开菜单或在主界面核对今日安排。", title, 0x30);
                    };
                }
                catch (Exception e)
                {
                    FailureLog.Write("workspace.tray-review-status", e, localOnly: true);
                    return null;
                }
            }
            void Open(string? batch, Guid? reviewEpoch = null)
            {
                try
                {
                    var info = new ProcessStartInfo(Path.Combine(app, "Yomori.exe"))
                    {
                        UseShellExecute = false, WorkingDirectory = app, ArgumentList = { "--host-workspace", id.ToString("N") }
                    };
                    if (batch != null)
                    {
                        info.ArgumentList.Add("--show-run");
                        info.ArgumentList.Add(batch);
                    }
                    else if (reviewEpoch is Guid epoch)
                    {
                        info.ArgumentList.Add("--review-today");
                        info.ArgumentList.Add(epoch.ToString("N"));
                    }
                    using var window = Process.Start(info);
                }
                catch (Exception e)
                {
                    FailureLog.Write("workspace.tray-open", e, localOnly: true);
                    MessageBoxW(0, "无法打开配套界面。请检查安装目录，并使用命令行客户端核对后台状态。", title, 0x30);
                }
            }
            string? displayed = null;
            long deadline = 0;
            tray.ShowRequested += (_, _) => Open(null);
            tray.BalloonClosed += clicked =>
            {
                var batch = displayed;
                displayed = null;
                if (clicked && batch != null) Open(batch);
                _pending.Set();
            };
            tray.ExitRequested += (_, _) =>
            {
                if (!exitWhenIdle()) MessageBoxW(0, "后台仍忙，请打开主界面，等待或停止当前批次后重试。", title, 0x30);
            };
            tray.RegistrationLost += (_, _) =>
            {
                _available = false;
                deadline = Environment.TickCount64 + 15000;
                FailureLog.Write("workspace.tray-lost", localOnly: true);
            };
            var installed = _available = tray.TryInstall();
            _ready.TrySetResult(installed);
            if (!installed) deadline = Environment.TickCount64 + 15000;
            var handles = new[] { _stop.SafeWaitHandle.DangerousGetHandle(), _pending.SafeWaitHandle.DangerousGetHandle() };
            while (true)
            {
                // On a lost close event, retire the old shell identity before reusing
                // the batch slot. Never route a late click to the next notification.
                bool needsTimer = displayed != null || !tray.IsInstalled;
                if (needsTimer && Environment.TickCount64 >= deadline)
                {
                    if (displayed != null && tray.IsInstalled)
                        FailureLog.Write("workspace.tray-timeout", correlation: displayed, localOnly: true);
                    _available = tray.IsInstalled ? tray.RetireWorkspaceBalloon() : tray.TryInstall();
                    if (_available)
                    {
                        displayed = null;
                        needsTimer = false;
                        _pending.Set();
                    }
                    else deadline = Environment.TickCount64 + 15000;
                }
                var timeout = needsTimer ? (uint)Math.Clamp(deadline - Environment.TickCount64, 0L, 60000L) : uint.MaxValue;
                var wait = MsgWaitForMultipleObjectsEx(2, handles, timeout, 0x04ff, 4);
                if (wait == 0) return;
                if (wait == 258) continue; // WAIT_TIMEOUT
                if (wait == 1)
                {
                    while (_available && displayed == null && _notices.TryDequeue(out var notice))
                    {
                        if (tray.NotifyWorkspace("Yomori · " + notice.Title, "点击查看本次运行记录。"))
                        {
                            displayed = notice.Batch;
                            deadline = Environment.TickCount64 + 60000;
                        }
                        else FailureLog.Write("workspace.tray-notify", correlation: notice.Batch, localOnly: true);
                    }
                    continue;
                }
                if (wait != 2) throw new InvalidOperationException("等待托盘消息失败。");
                while (PeekMessageW(out var msg, 0, 0, 0, 1)) DispatchMessageW(ref msg);
                if (displayed == null) _available = tray.IsInstalled;
            }
        }
        catch (Exception e) { FailureLog.Write("workspace.tray", e, localOnly: true); }
        finally { _available = false; _ready.TrySetResult(false); }
    }
    public void Dispose()
    {
        _stop.Set();
        if (_thread.Join(TimeSpan.FromSeconds(2))) { _stop.Dispose(); _pending.Dispose(); }
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Id;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public TrayNative.POINT Point;
        public uint Private;
    }
    [DllImport("user32.dll")] private static extern bool PeekMessageW(out Message msg, nint hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern nint DispatchMessageW(ref Message msg);
    [DllImport("user32.dll")] private static extern uint MsgWaitForMultipleObjectsEx(uint count, nint[] handles, uint timeout, uint mask, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int MessageBoxW(nint hwnd, string text, string title, uint type);
}
