using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using WinRT;

namespace Yomori.Services;

internal static class SubtaskWindowCapture
{
    internal sealed record Snapshot(Bitmap Image, string Process, string Title, Rectangle CaptureBounds,
        Rectangle WindowBounds) : IDisposable
    {
        public void Dispose() => Image.Dispose();

        public (double X, double Y) ToWindowRelative(double x, double y) =>
            ((CaptureBounds.Left - WindowBounds.Left + x * CaptureBounds.Width) / WindowBounds.Width,
             (CaptureBounds.Top - WindowBounds.Top + y * CaptureBounds.Height) / WindowBounds.Height);
    }

    private sealed record Target(IntPtr Handle, uint ProcessId, Rectangle CaptureBounds, Rectangle WindowBounds);

    internal static async Task<Snapshot?> PickAndCaptureAsync(IntPtr owner, string correlation)
    {
        var stage = "check-support";
        try
        {
            if (!GraphicsCaptureSession.IsSupported())
            {
                throw new InvalidOperationException("当前设备不支持 Windows 窗口捕获。");
            }

            stage = "pick-window";
            var picker = new GraphicsCapturePicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, owner);
            var item = await picker.PickSingleItemAsync();
            if (item is null) return null;

            stage = "resolve-window";
            var title = item.DisplayName;
            var size = item.Size;
            var target = FindTarget(title, size, correlation);
            stage = "read-process";
            using var process = Process.GetProcessById(checked((int)target.ProcessId));
            var processName = process.ProcessName;
            stage = "create-device";
            using var device = CreateDevice(correlation);
            stage = "wrap-device";
            var captureDevice = WrapDevice(device);
            stage = "create-frame-pool";
            using var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(captureDevice,
                DirectXPixelFormat.B8G8R8A8UIntNormalized, 1, size);
            stage = "start-session";
            using var session = pool.CreateCaptureSession(item);
            if (Windows.Foundation.Metadata.ApiInformation.IsPropertyPresent(
                    "Windows.Graphics.Capture.GraphicsCaptureSession", "IsCursorCaptureEnabled"))
            {
                session.IsCursorCaptureEnabled = false;
            }
            session.StartCapture();

            var deadline = Stopwatch.StartNew();
            stage = "read-frame";
            while (deadline.Elapsed < TimeSpan.FromSeconds(4))
            {
                using var frame = pool.TryGetNextFrame();
                if (frame is null)
                {
                    await Task.Delay(25);
                    continue;
                }

                stage = "verify-window";
                if (frame.ContentSize.Width != size.Width || frame.ContentSize.Height != size.Height
                    || FindTarget(title, size, correlation) != target)
                {
                    throw new InvalidOperationException("截图期间目标窗口发生变化，请重新截屏。");
                }

                stage = "copy-surface";
                using var pixels = await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface, BitmapAlphaMode.Ignore);
                stage = "encode-png";
                using var stream = new InMemoryRandomAccessStream();
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
                encoder.SetSoftwareBitmap(pixels);
                encoder.BitmapTransform.Bounds = new BitmapBounds { Width = (uint)size.Width, Height = (uint)size.Height };
                await encoder.FlushAsync();
                stage = "read-png";
                stream.Seek(0);
                using var reader = new DataReader(stream);
                var length = checked((uint)stream.Size);
                if (await reader.LoadAsync(length) != length) throw new IOException("截图读取不完整。");
                var bytes = new byte[checked((int)length)];
                reader.ReadBytes(bytes);
                using var png = new MemoryStream(bytes);
                using var decoded = new Bitmap(png);
                var snapshot = new Snapshot(new Bitmap(decoded), processName, title, target.CaptureBounds, target.WindowBounds);
                stage = "dispose-capture";
                return snapshot;
            }

            stage = "first-frame-timeout";
            throw new TimeoutException("未收到目标窗口的画面，请恢复窗口后重试。");
        }
        catch (Exception ex)
        {
            FailureLog.Write($"subtask-capture.{stage}", ex, correlation);
            throw;
        }
    }

    private static Target FindTarget(string title, SizeInt32 size, string correlation)
    {
        if (string.IsNullOrWhiteSpace(title) || size.Width <= 0 || size.Height <= 0
            || size.Width > 16384 || size.Height > 16384)
        {
            throw new InvalidOperationException("请选择有标题的应用窗口。");
        }

        var matches = new List<Target>();
        // 原生选取器返回捕获对象，不直接返回 HWND。用标题和捕获尺寸校验回放目标。
        var enumerated = NativeMethods.EnumWindows((window, _) =>
        {
            if (!NativeMethods.IsWindowVisible(window) || NativeMethods.IsIconic(window)) return true;
            var length = NativeMethods.GetWindowTextLengthW(window);
            if (length == 0) return true;
            var text = new StringBuilder(length + 1);
            NativeMethods.GetWindowTextW(window, text, text.Capacity);
            if (!string.Equals(text.ToString(), title, StringComparison.OrdinalIgnoreCase)) return true;
            if (!NativeMethods.GetWindowRect(window, out var windowRect))
            {
                FailureLog.Write("subtask-capture.window-rect", correlation: correlation,
                    code: Marshal.GetLastWin32Error(), level: FailureLog.Level.Warning);
                return true;
            }

            var bounds = ToRectangle(windowRect);
            var result = DwmGetWindowAttribute(window, 9, out var frameRect, Marshal.SizeOf<NativeMethods.NativeRect>());
            if (result != 0)
            {
                FailureLog.Write("subtask-capture.dwm-bounds-fallback", correlation: correlation,
                    code: result, level: FailureLog.Level.Warning);
            }
            var capture = result == 0 ? ToRectangle(frameRect) : bounds;
            if (capture.Width != size.Width || capture.Height != size.Height)
            {
                if (bounds.Width != size.Width || bounds.Height != size.Height) return true;
                capture = bounds;
            }

            if (NativeMethods.GetWindowThreadProcessId(window, out var pid) == 0)
            {
                FailureLog.Write("subtask-capture.window-process", correlation: correlation,
                    code: Marshal.GetLastWin32Error(), level: FailureLog.Level.Warning);
                return true;
            }
            matches.Add(new Target(window, pid, capture, bounds));
            return true;
        }, IntPtr.Zero);
        if (!enumerated) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法枚举可截取的窗口。");

        if (matches.Count != 1 || matches[0].ProcessId == (uint)Environment.ProcessId)
        {
            throw new InvalidOperationException("请选择一个可唯一识别的目标应用窗口。若有同名、同尺寸的窗口，请先关闭其他窗口。");
        }
        return matches[0];
    }

    private static Rectangle ToRectangle(NativeMethods.NativeRect rect) =>
        Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);

    private static ID3D11Device CreateDevice(string correlation)
    {
        var levels = new[] { FeatureLevel.Level_11_0, FeatureLevel.Level_10_1 };
        var result = D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport, levels, out var device);
        if (result.Success && device is not null) return device;
        FailureLog.Write("subtask-capture.hardware-device-fallback", correlation: correlation,
            code: result.Code, level: FailureLog.Level.Warning);
        device?.Dispose();
        result = D3D11.D3D11CreateDevice(null, DriverType.Warp, DeviceCreationFlags.BgraSupport, levels, out device);
        if (result.Success && device is not null) return device;
        FailureLog.Write("subtask-capture.warp-device", correlation: correlation, code: result.Code);
        device?.Dispose();
        throw new InvalidOperationException("无法初始化 Windows 窗口捕获设备。");
    }

    private static IDirect3DDevice WrapDevice(ID3D11Device device)
    {
        using var dxgi = device.QueryInterface<IDXGIDevice>();
        Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out var pointer));
        try
        {
            return MarshalInterface<IDirect3DDevice>.FromAbi(pointer);
        }
        finally
        {
            Marshal.Release(pointer);
        }
    }

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr device, out IntPtr captureDevice);

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out NativeMethods.NativeRect rect, int size);
}
