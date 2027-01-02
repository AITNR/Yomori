using System.Runtime.InteropServices;
using Yomori.Services;

namespace Yomori.Backend.Windows;

// A fixed, cloaked composition target on the graphics STA. SetContent acquires its own
// reference to the native presenter's borrowed swap chain. No frame pixels go through IPC.
internal sealed unsafe class CompositionWindow : IDisposable
{
    private IntPtr _device, _target, _visual, _chain;
    public IntPtr Window { get; private set; }
    public CompositionWindow(int width, int height)
    {
        Window = NativeMethods.CreateWindowExW(0x00200000, "STATIC", "Yomori GPU", 0x82000000,
            0, 0, width, height, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (Window == IntPtr.Zero) throw new InvalidOperationException("无法创建 GPU 呈现窗口。");
        int cloak = 1;
        if (DwmSetWindowAttribute(Window, 13, ref cloak, 4) < 0 ||
            DwmGetWindowAttribute(Window, 14, out int flags, 4) < 0 || (flags & 1) == 0)
        {
            Dispose();
            throw new InvalidOperationException("GPU 呈现窗口未能隐藏，已拒绝显示。");
        }
        NativeMethods.ShowWindow(Window, 4);
        if (DwmGetWindowAttribute(Window, 14, out flags, 4) < 0 || (flags & 1) == 0)
        {
            Dispose();
            throw new InvalidOperationException("GPU 呈现窗口未保持隐藏。");
        }
    }
    // SDK order from dxgi.h and dcomp.h. All pointers are owned by this STA except the
    // input swap chain. Only the base IDCompositionDevice, Target and Visual are used.
    private static nint Slot(nint instance, int index) => (*(nint**)instance)[index];
    private static void Check(int hr) => Marshal.ThrowExceptionForHR(hr);
    private static void Assign(nint obj, int index, nint value) =>
        Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)Slot(obj, index))(obj, value));
    private void Commit() => Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(_device, 3))(_device));
    public void Bind(nint chain, uint width, uint height)
    {
        if (chain == 0 || width is 0 or > 8192 || height is 0 or > 8192) throw new InvalidDataException("交换链尺寸无效。");
        if (!NativeMethods.GetClientRect(Window, out var rect)) throw new InvalidDataException("呈现窗口已失效。");
        if ((rect.Right != width || rect.Bottom != height) && !NativeMethods.MoveWindow(Window, 0, 0, (int)width, (int)height, false))
            throw new InvalidOperationException("GPU 呈现窗口尺寸更新失败。");
        if (_chain == chain) return;
        if (_device == 0)
        {
            var dxgiId = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
            nint dxgi = 0;
            // IDXGIDeviceSubObject::GetDevice, slot 7 after IUnknown and IDXGIObject.
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(chain, 7))(chain, &dxgiId, &dxgi));
            try
            {
                var deviceId = new Guid("C37EA93A-E7AA-450D-B16F-9746CB0407F3");
                Check(DCompositionCreateDevice(dxgi, ref deviceId, out _device));
            }
            finally { Marshal.Release(dxgi); }
            nint target = 0;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, int, nint*, int>)Slot(_device, 6))(_device, Window, 1, &target));
            _target = target;
            nint visual = 0;
            Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(_device, 7))(_device, &visual));
            _visual = visual;
            Assign(_target, 3, _visual); // IDCompositionTarget::SetRoot
        }
        Assign(_visual, 15, chain); // IDCompositionVisual::SetContent
        Commit();
        _chain = chain;
    }
    public void Dispose()
    {
        if (_visual != 0) Marshal.Release(_visual);
        if (_target != 0) Marshal.Release(_target);
        if (_device != 0) Marshal.Release(_device);
        _visual = _target = _device = _chain = 0;
        if (Window != 0) NativeMethods.DestroyWindow(Window);
        Window = 0;
    }
    [DllImport("dcomp.dll")] private static extern int DCompositionCreateDevice(nint dxgi, ref Guid iid, out nint device);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);
}
