using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Yomori.Models;

namespace Yomori.Services;

internal static class StartupClickBroker
{
    private const int WhMouseLl = 14;
    private const int WhKeyboardLl = 13;
    private const int WmLButtonDown = 0x0201;
    private const int WmLButtonUp = 0x0202;
    private const int WmKeyDown = 0x0100;
    private const int WmSysKeyDown = 0x0104;
    private const int VkEscape = 0x1B;
    private static string Store => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Yomori", "StartupClick");
    private static string Worker => Path.Combine(AppContext.BaseDirectory, "keyword-uia", "Yomori.KeywordUia.exe");

    internal readonly record struct PhysicalPoint(int X, int Y);

    internal static async Task<StartupClickResponse> PickLocalAsync(string action, CancellationToken cancellation)
    {
        var point = await CaptureNextClickAsync(cancellation);
        return await PickAtPhysicalPointAsync(action, point.X, point.Y, cancellation);
    }

    internal static Task<StartupClickResponse> PickAtPhysicalPointAsync(string action, int x, int y,
        CancellationToken cancellation) => CallHelperAsync(new StartupClickRequest
        {
            Action = action,
            ExcludePid = Environment.ProcessId,
            X = x,
            Y = y,
        }, TimeSpan.FromSeconds(8), cancellation);

    internal static Task<StartupClickResponse> ExecuteLocalAsync(StartupClickSettings settings, int targetPid,
        CancellationToken cancellation) => CallHelperAsync(new StartupClickRequest
        {
            Action = "execute",
            TargetPid = targetPid,
            TimeoutMs = 25000,
            Target = StartupClickProtocolMapper.FromSettings(settings),
        }, TimeSpan.FromSeconds(32), cancellation);

    internal static string Explain(string code) => code switch
    {
        "invalid-config" => "启动后点击配置不完整，请填写窗口关键词和按钮名称，或重新标注。",
        "pick-timeout" => "读取标注目标超时，请在主控桌面重新标注。",
        "timeout" => "启动后未能在 25 秒内找到唯一目标窗口和按钮，请检查名称或重新标注。",
        "ambiguous-window" => "发现多个符合条件的窗口，请标注窗口或补充窗口身份。",
        "ambiguous-button" => "发现多个相同按钮，请重新标注具体控件。",
        "target-changed" => "窗口布局已变化，请重新标注按钮。",
        "target-obscured" => "按位置点击的目标被其他窗口遮挡，请移开遮挡窗口后重试。",
        "position-not-ready" => "按位置点击无法确认目标窗口布局或遮挡状态，请重新标注落点。",
        "cancelled" => "启动后点击已取消。",
        "sent-unconfirmed" => "点击已尝试发送，结果无法确认；本次不重复点击，继续按任务原完成判断监控。",
        "read-failed" => "控件助手无法读取或操作目标，请检查窗口权限和桌面状态。",
        "button-unavailable" => "目标控件当前不可调用，请重新标注。",
        _ => "启动后点击执行失败，请重新标注目标并检查目标程序是否可交互。",
    };

    private static async Task<PhysicalPoint> CaptureNextClickAsync(CancellationToken cancellation)
    {
        using var hooks = new PointerPickHooks();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        try { return await hooks.WaitAsync(timeout.Token); }
        catch (OperationCanceledException error) when (!cancellation.IsCancellationRequested)
        {
            FailureLog.Write("startup-click.pick-timeout", error, level: FailureLog.Level.Warning, localOnly: true);
            throw new TimeoutException("等待标注选择超过 90 秒。\nEsc 或取消按钮可提前退出。");
        }
    }

    private static async Task<StartupClickResponse> CallHelperAsync(StartupClickRequest request,
        TimeSpan timeout, CancellationToken cancellation)
    {
        Directory.CreateDirectory(Store);
        var key = request.Id = Guid.NewGuid().ToString("N");
        var dir = Path.Combine(Store, key);
        Directory.CreateDirectory(dir);
        var input = Path.Combine(dir, "request.json");
        var output = Path.Combine(dir, "reply.json");
        request.CancelPath = Path.Combine(dir, "cancel");
        request.AttemptPath = Path.Combine(dir, "attempt");
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timer.CancelAfter(timeout);
        using var cancelMarker = cancellation.Register(() =>
        {
            try { File.WriteAllText(request.CancelPath, string.Empty); }
            catch (Exception error) { FailureLog.Write("startup-click.write-cancel", error, localOnly: true); }
        });
        Process? child = null;
        var deferCleanup = false;
        try
        {
            using (var stream = new FileStream(input, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                new DataContractJsonSerializer(typeof(StartupClickRequest)).WriteObject(stream, request);
            timer.Token.ThrowIfCancellationRequested();
            child = StartHelper(input, output);
            try { await child.WaitForExitAsync(timer.Token); }
            catch (OperationCanceledException cancellationError)
            {
                var callerCancelled = cancellation.IsCancellationRequested;
                FailureLog.Write(callerCancelled ? "startup-click.helper-cancelled" : "startup-click.helper-wait-timeout",
                    cancellationError, correlation: key, level: callerCancelled ? FailureLog.Level.Info : FailureLog.Level.Warning,
                    localOnly: true);
                try { File.WriteAllText(request.CancelPath, string.Empty); }
                catch (Exception error) { FailureLog.Write("startup-click.cancel-marker", error, localOnly: true); }
                if (!child.HasExited)
                {
                    try { child.Kill(entireProcessTree: true); }
                    catch (Exception error) { FailureLog.Write("startup-click.stop-helper", error, localOnly: true); }
                    if (!await WaitForExitBrieflyAsync(child))
                    {
                        // Keep the cancellation marker and request directory until the helper is
                        // known to have exited; it checks the marker before it can send input.
                        deferCleanup = true;
                        var attempted = File.Exists(request.AttemptPath);
                        if (cancellation.IsCancellationRequested && !attempted) throw;
                        return new StartupClickResponse
                        {
                            Code = attempted ? "sent-unconfirmed" : TimeoutCode(request),
                            Message = Explain(attempted ? "sent-unconfirmed" : TimeoutCode(request)),
                        };
                    }
                }
                if (File.Exists(request.AttemptPath))
                    return new StartupClickResponse { Code = "sent-unconfirmed", Message = Explain("sent-unconfirmed") };
                if (cancellation.IsCancellationRequested) throw;
                return new StartupClickResponse
                {
                    Code = TimeoutCode(request),
                    Message = Explain(TimeoutCode(request)),
                };
            }

            if (child.ExitCode != 0 || !File.Exists(output) || new FileInfo(output).Length > 262144)
                return new StartupClickResponse
                {
                    Code = File.Exists(request.AttemptPath) ? "sent-unconfirmed" : "read-failed",
                    Message = Explain(File.Exists(request.AttemptPath) ? "sent-unconfirmed" : "read-failed"),
                };

            try
            {
                using var reply = File.OpenRead(output);
                var result = (StartupClickResponse)new DataContractJsonSerializer(typeof(StartupClickResponse)).ReadObject(reply);
                if (string.Equals(result.Id, key, StringComparison.Ordinal)) return result;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Runtime.Serialization.SerializationException or ArgumentException)
            {
                FailureLog.Write("startup-click.read-reply", error, localOnly: true);
            }
            var attemptedAfterInvalidReply = File.Exists(request.AttemptPath);
            return new StartupClickResponse
            {
                Code = attemptedAfterInvalidReply ? "sent-unconfirmed" : "read-failed",
                Message = Explain(attemptedAfterInvalidReply ? "sent-unconfirmed" : "read-failed"),
            };
        }
        finally
        {
            cancelMarker.Dispose();
            if (child is not null && !child.HasExited) deferCleanup = true;
            if (deferCleanup && child is not null)
                _ = CleanupAfterExitAsync(child, dir, input, output, request.CancelPath, request.AttemptPath);
            else
            {
                child?.Dispose();
                Cleanup(dir, input, output, request.CancelPath, request.AttemptPath);
            }
        }
    }

    private static string TimeoutCode(StartupClickRequest request) =>
        request.Action == "execute" ? "timeout" : "pick-timeout";

    private static async Task<bool> WaitForExitBrieflyAsync(Process child)
    {
        try
        {
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
            return true;
        }
        catch (TimeoutException error)
        {
            FailureLog.Write("startup-click.helper-cleanup-timeout", error, level: FailureLog.Level.Warning, localOnly: true);
            return false;
        }
        catch (InvalidOperationException error)
        {
            FailureLog.Write("startup-click.helper-cleanup-already-exited", error, level: FailureLog.Level.Info, localOnly: true);
            return true;
        }
    }

    private static async Task CleanupAfterExitAsync(Process child, string dir, string input, string output,
        string cancel, string attempt)
    {
        try { await child.WaitForExitAsync(); }
        catch (Exception error) { FailureLog.Write("startup-click.join-helper", error, localOnly: true); }
        child.Dispose();
        Cleanup(dir, input, output, cancel, attempt);
    }

    private static void Cleanup(string dir, string input, string output, string cancel, string attempt)
    {
        try { File.Delete(input); File.Delete(output); File.Delete(cancel); File.Delete(attempt); Directory.Delete(dir); }
        catch (Exception error) { FailureLog.Write("startup-click.cleanup", error, localOnly: true); }
    }

    private static Process StartHelper(string input, string output)
    {
        var expected = typeof(StartupClickBroker).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(attribute => attribute.Key == "Yomori.KeywordUia.SHA256")?.Value;
        using var file = new FileStream(Worker, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (expected is null || !expected.Equals(Convert.ToHexString(SHA256.HashData(file)), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("运行包缺少已校验的控件助手。");

        var start = new ProcessStartInfo(Worker)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(Worker)!,
        };
        start.ArgumentList.Add("startup-click");
        start.ArgumentList.Add(input);
        start.ArgumentList.Add(output);
        return Process.Start(start) ?? throw new InvalidOperationException("启动控件助手失败。");
    }

    private sealed class PointerPickHooks : IDisposable
    {
        private readonly TaskCompletionSource<PhysicalPoint> _picked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly HookProc _mouseProc;
        private readonly HookProc _keyboardProc;
        private IntPtr _mouseHook;
        private IntPtr _keyboardHook;
        private bool _down;

        internal PointerPickHooks()
        {
            _mouseProc = MouseCallback;
            _keyboardProc = KeyboardCallback;
            var module = GetModuleHandle(null);
            _mouseHook = SetWindowsHookEx(WhMouseLl, _mouseProc, module, 0);
            if (_mouseHook == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法进入全局标注模式。");
            _keyboardHook = SetWindowsHookEx(WhKeyboardLl, _keyboardProc, module, 0);
            if (_keyboardHook == IntPtr.Zero)
            {
                UnhookWindowsHookEx(_mouseHook);
                _mouseHook = IntPtr.Zero;
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法注册 Esc 取消快捷键。");
            }
        }

        internal Task<PhysicalPoint> WaitAsync(CancellationToken cancellation)
        {
            cancellation.Register(() => _picked.TrySetCanceled(cancellation));
            return _picked.Task;
        }

        private IntPtr MouseCallback(int code, IntPtr message, IntPtr data)
        {
            if (code < 0 || _picked.Task.IsCompleted) return CallNextHookEx(_mouseHook, code, message, data);
            var kind = message.ToInt32();
            if (kind == WmLButtonDown)
            {
                _ = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(data).Point;
                _down = true;
                return new IntPtr(1);
            }
            if (kind == WmLButtonUp && _down)
            {
                var point = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(data).Point;
                _down = false;
                _picked.TrySetResult(new(point.X, point.Y));
                return new IntPtr(1);
            }
            return CallNextHookEx(_mouseHook, code, message, data);
        }

        private IntPtr KeyboardCallback(int code, IntPtr message, IntPtr data)
        {
            if (code >= 0 && !_picked.Task.IsCompleted && message.ToInt32() is WmKeyDown or WmSysKeyDown)
            {
                var key = Marshal.ReadInt32(data);
                if (key == VkEscape)
                {
                    _picked.TrySetCanceled();
                    return new IntPtr(1);
                }
            }
            return CallNextHookEx(_keyboardHook, code, message, data);
        }

        public void Dispose()
        {
            if (_mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
            if (_keyboardHook != IntPtr.Zero) { UnhookWindowsHookEx(_keyboardHook); _keyboardHook = IntPtr.Zero; }
            GC.KeepAlive(_mouseProc);
            GC.KeepAlive(_keyboardProc);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)] private struct MSLLHOOKSTRUCT { public POINT Point; public uint MouseData; public uint Flags; public uint Time; public UIntPtr ExtraInfo; }
    private delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int idHook, HookProc callback, IntPtr module, uint threadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? moduleName);
}
