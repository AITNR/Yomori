// WH_KEYBOARD_LL 低级键盘钩子（计划书 §5.3.1 / §6 M3）。
// 全屏且画面聚焦时：所有击键（含 Win / Alt+Tab / Ctrl+Esc 系统组合）转投远端并拦截本地；
// **生命周期纪律**：退出全屏 / 失焦 / 断开连接 → 立即 Remove()（挂/摘各写一条日志）。
// 注意：必须在带消息泵的线程（UI 线程）Install；回调同步执行，不可做耗时操作。
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Yomori.Services
{
    /// <summary>
    /// 返回 true = 拦截该键（已转投远端）；false = 放行给本地系统。
    /// 参数：(virtualKey, hardwareScanCode, isExtendedKey, isKeyDown)。
    /// </summary>
    internal delegate bool LowLevelKeyInterceptor(ulong virtualKey, ushort scanCode, bool isExtendedKey, bool isKeyDown);

    internal sealed class LowLevelKeyboardHook : IDisposable
    {
        private const int WH_KEYBOARD_LL = 13;
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_SYSKEYDOWN = 0x0104;
        private const int ERROR_INVALID_HOOK_HANDLE = 1404;

        private IntPtr _hook;
        private readonly LowLevelKeyInterceptor _interceptor;
        private readonly Action<string> _log;
        private readonly string _correlation;
        private bool _acceptInput;
        private GCHandle _callbackRoot;
        private int _callbackFailures;
        private string? _lastCallbackOperation;
        private Exception? _lastCallbackError;
        private long _callbackFailureBegan;
        private long _lastCallbackReport;

        private readonly LowLevelKeyboardProc _proc;

        public bool Active => _acceptInput;

        public LowLevelKeyboardHook(LowLevelKeyInterceptor interceptor, Action<string> log, string? correlation = null)
        {
            _interceptor = interceptor ?? throw new ArgumentNullException(nameof(interceptor));
            _log = log ?? (_ => { });
            _correlation = correlation ?? Guid.NewGuid().ToString("N")[..12];
            _proc = HookProc;
        }

        public bool Install()
        {
            if (Active)
            {
                return true;
            }
            if (_hook != IntPtr.Zero)
            {
                Remove();
                if (_hook != IntPtr.Zero) return false;
            }

            var module = GetModuleHandleW(null);
            if (module == IntPtr.Zero)
            {
                FailureLog.Write("rdp-keyboard.get-module", correlation: _correlation, code: Marshal.GetLastPInvokeError());
                Report("键盘钩子挂载失败：无法获取程序模块");
                return false;
            }

            _hook = SetWindowsHookExW(WH_KEYBOARD_LL, _proc, module, 0);
            if (_hook == IntPtr.Zero)
            {
                FailureLog.Write("rdp-keyboard.install", correlation: _correlation, code: Marshal.GetLastPInvokeError());
                Report("键盘钩子挂载失败");
                return false;
            }

            _acceptInput = true;
            Report("键盘钩子已挂（全屏接管生效）");
            return true;
        }

        public void Remove()
        {
            _acceptInput = false;
            var hadHook = _hook != IntPtr.Zero;
            var error = hadHook && !UnhookWindowsHookEx(_hook) ? Marshal.GetLastPInvokeError() : (int?)null;
            if (error is null or ERROR_INVALID_HOOK_HANDLE)
            {
                _hook = IntPtr.Zero;
                if (_callbackRoot.IsAllocated) _callbackRoot.Free();
            }
            else if (!_callbackRoot.IsAllocated)
            {
                // Windows may still call the delegate. Keep it rooted and pass input through.
                _callbackRoot = GCHandle.Alloc(_proc);
            }

            if (_callbackFailures > 0)
            {
                FailureLog.Write("rdp-keyboard.callback-ended", _lastCallbackError, _correlation,
                    level: FailureLog.Level.Warning, observations: _callbackFailures,
                    elapsedMs: (long)Stopwatch.GetElapsedTime(_callbackFailureBegan).TotalMilliseconds);
                _callbackFailures = 0;
                _lastCallbackOperation = null;
                _lastCallbackError = null;
            }
            if (error is not null) FailureLog.Write("rdp-keyboard.unhook", correlation: _correlation, code: error);
            if (hadHook) Report(_hook == IntPtr.Zero
                ? "键盘钩子已摘（退出全屏接管）"
                : "键盘接管已停用，Windows 尚未确认移除钩子");
        }

        private IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam)
        {
            if (_acceptInput && code >= 0)
            {
                // ⚠️ lParam 是 KBDLLHOOKSTRUCT*，字段偏移必须走结构体（Models/RdpInputMapper.ReadHookKey）。
                // 这里曾经手算成 scanCode(8)/flags(16)，实际是 scanCode(4)/flags(8) ——
                // 于是 keyup 把 flags 的 LLKHF_UP(0x80) 当成扫描码发出去，远端永远收不到抬起。
                try
                {
                    var (vk, scanCode, extended) = Yomori.Models.RdpInputMapper.ReadHookKey(lParam);
                    var isDown = wParam.ToInt64() is WM_KEYDOWN or WM_SYSKEYDOWN;
                    if (_interceptor(vk, scanCode, extended, isDown))
                    {
                        return new IntPtr(1); // 拦截
                    }
                }
                catch (Exception error)
                {
                    ReportCallbackFailure("rdp-keyboard.intercept", error);
                }
            }
            return CallNextHookEx(_hook, code, wParam, lParam);
        }

        internal void ReportExitDispatchRejected() => ReportCallbackFailure("rdp-keyboard.enqueue-exit", null);

        private void ReportCallbackFailure(string operation, Exception? error)
        {
            // The hook and its owner run on the window thread. Only the immutable report crosses threads.
            if (_callbackFailures == 0) _callbackFailureBegan = Stopwatch.GetTimestamp();
            var reportNow = _callbackFailures == 0 || _lastCallbackOperation != operation ||
                _lastCallbackError?.GetType() != error?.GetType() || _lastCallbackError?.HResult != error?.HResult ||
                Stopwatch.GetElapsedTime(_lastCallbackReport) >= TimeSpan.FromMinutes(1);
            if (_callbackFailures < int.MaxValue) _callbackFailures++;
            _lastCallbackOperation = operation;
            _lastCallbackError = error;
            if (!reportNow) return;

            _lastCallbackReport = Stopwatch.GetTimestamp();
            ThreadPool.UnsafeQueueUserWorkItem(static report =>
                FailureLog.Write(report.Operation, report.Error, report.Correlation, level: FailureLog.Level.Warning,
                    observations: report.Count),
                (Operation: operation, Error: error, Correlation: _correlation, Count: _callbackFailures), preferLocal: false);
        }

        private void Report(string message)
        {
            try { _log(message); }
            catch (Exception error) { FailureLog.Write("rdp-keyboard.log-callback", error, _correlation, level: FailureLog.Level.Warning); }
        }

        public void Dispose()
        {
            Remove();
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookExW(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        private static extern IntPtr GetModuleHandleW(string? lpModuleName);

        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);
    }
}
