using System.ComponentModel;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Yomori.Services;

// Each slot is owned by the Agent until Ready, then by the reader until Writable.
// A presented slot stays with the reader until the presentation manager retires it.
internal sealed unsafe class DirectGpuPresentation : IDisposable
{
    private static readonly Guid FactoryId = new("8FB37B58-1D74-4F64-A49C-1F97A80A2EC0");
    internal static bool Enabled { get; } = !Array.Exists(Environment.GetCommandLineArgs(),
        arg => arg == "--direct-gpu-no-present");

    private sealed class Slot
    {
        public ID3D11Texture2D? Texture;
        public IntPtr Handle, Buffer, Available, Ready, Writable;
        public bool Submitted;
    }

    private readonly Slot[] _slots = { new(), new() };
    private IntPtr _manager, _surface, _handle, _lost;
    private Slot? _ready;
    private Slot? _current;
    private int _next;
    public IntPtr Handle => _handle;
    public ID3D11Texture2D? CurrentTexture => _current?.Texture;

    public DirectGpuPresentation(ID3D11Device device, uint width, uint height, string name, string? sid)
    {
        IntPtr factory = IntPtr.Zero;
        IntPtr descriptor = IntPtr.Zero;
        try
        {
            Check(CreatePresentationFactory(device.NativePointer, FactoryId, out factory), "CreatePresentationFactory");
            var supported = (delegate* unmanaged[Stdcall]<IntPtr, byte>)Vtbl(factory)[3];
            if (supported(factory) == 0) throw new NotSupportedException("Composition Swapchain");
            _manager = GetObject(factory, 5, "CreatePresentationManager");
            _lost = GetObject(_manager, 12, "GetLostEvent");
            Check(DCompositionCreateSurfaceHandle(3, IntPtr.Zero, out _handle), "DCompositionCreateSurfaceHandle");
            _surface = GetObject(_manager, 4, _handle, "CreatePresentationSurface");
            var alpha = (delegate* unmanaged[Stdcall]<IntPtr, uint, int>)Vtbl(_surface)[6];
            Check(alpha(_surface, 3), "SetAlphaMode"); // DXGI_ALPHA_MODE_IGNORE
            int* rect = stackalloc int[] { 0, 0, checked((int)width), checked((int)height) };
            var sourceRect = (delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Vtbl(_surface)[7];
            Check(sourceRect(_surface, rect), "SetSourceRect");

            if (!DirectGpuControlBlock.TryCreateSecurityDescriptorForSid(sid, out descriptor, out var error))
                throw new InvalidOperationException($"共享显存 ACL 创建失败 ({error})");
            var attributes = new RdpD3DRenderer.Win32SecurityAttributes
            {
                nLength = (uint)sizeof(RdpD3DRenderer.Win32SecurityAttributes),
                lpSecurityDescriptor = descriptor,
            };
            for (int i = 0; i < _slots.Length; i++)
            {
                var slot = _slots[i];
                slot.Texture = device.CreateTexture2D(new Texture2DDescription
                {
                    Width = width, Height = height, MipLevels = 1, ArraySize = 1,
                    Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
                    MiscFlags = ResourceOptionFlags.Shared | ResourceOptionFlags.SharedNTHandle,
                });
                slot.Texture.EvictionPriority = unchecked((uint)ResourcePriority.Maximum);
                slot.Handle = RdpD3DRenderer.CreateNamedTextureHandle(slot.Texture, $"{name}_{i}", descriptor);
                slot.Buffer = GetObject(_manager, 3, slot.Texture.NativePointer, "AddBufferFromResource");
                slot.Available = GetObject(slot.Buffer, 3, "GetAvailableEvent");
                slot.Ready = CreateSlotEvent(&attributes, $"{name}_ready{i}", false);
                slot.Writable = CreateSlotEvent(&attributes, $"{name}_write{i}", true);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
        finally
        {
            Release(factory);
            DirectGpuControlBlock.FreeSecurityDescriptor(descriptor);
        }
    }

    public ID3D11Texture2D? TakeReadyTexture()
    {
        if (Signaled(_lost)) throw new InvalidOperationException("Presentation manager lost");
        foreach (var slot in _slots)
        {
            if (slot.Submitted && Signaled(slot.Available))
            {
                if (ReferenceEquals(_current, slot)) _current = null;
                Return(slot);
            }
        }
        for (int i = 0; _ready is null && i < _slots.Length; i++)
        {
            int index = (_next + i) % _slots.Length;
            if (Signaled(_slots[index].Ready))
            {
                _ready = _slots[index];
                _next = (index + 1) % _slots.Length;
            }
        }
        return _ready?.Texture;
    }

    public void RejectReadyTexture()
    {
        if (_ready is null) return;
        Return(_ready);
        _ready = null;
    }

    public void PresentReadyTexture()
    {
        var slot = _ready ?? throw new InvalidOperationException("No ready presentation buffer");
        var setBuffer = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Vtbl(_surface)[4];
        Check(setBuffer(_surface, slot.Buffer), "SetBuffer");
        var present = (delegate* unmanaged[Stdcall]<IntPtr, int>)Vtbl(_manager)[9];
        Check(present(_manager), "Present");
        slot.Submitted = true;
        _current = slot;
        _ready = null;
    }

    private static void Return(Slot slot)
    {
        if (!SetEvent(slot.Writable)) throw new Win32Exception();
        slot.Submitted = false;
    }

    private static bool Signaled(IntPtr handle) => WaitForSingleObject(handle, 0) switch
    {
        0 => true,
        258 => false,
        _ => throw new Win32Exception(),
    };

    private static IntPtr CreateSlotEvent(RdpD3DRenderer.Win32SecurityAttributes* attributes, string name, bool signaled)
    {
        var handle = CreateEventW(attributes, false, signaled, name);
        int error = Marshal.GetLastWin32Error();
        if (handle != IntPtr.Zero && error != 183) return handle;
        Close(handle);
        throw new Win32Exception(error);
    }

    private static IntPtr* Vtbl(IntPtr instance) => *(IntPtr**)instance;
    private static IntPtr GetObject(IntPtr instance, int index, string method)
    {
        IntPtr result;
        var call = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Vtbl(instance)[index];
        Check(call(instance, &result), method);
        return result;
    }

    private static IntPtr GetObject(IntPtr instance, int index, IntPtr argument, string method)
    {
        IntPtr result;
        var call = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Vtbl(instance)[index];
        Check(call(instance, argument, &result), method);
        return result;
    }

    private static void Check(int hr, string method)
    {
        if (hr < 0) throw new COMException($"{method}: 0x{hr:X8}", hr);
    }

    public void Dispose()
    {
        Release(_surface);
        Release(_manager);
        Close(_lost);
        Close(_handle);
        foreach (var slot in _slots)
        {
            Release(slot.Buffer);
            Close(slot.Available);
            Close(slot.Ready);
            Close(slot.Writable);
            Close(slot.Handle);
            slot.Texture?.Dispose();
        }
    }

    private static void Release(IntPtr ptr) { if (ptr != IntPtr.Zero) Marshal.Release(ptr); }
    private static void Close(IntPtr handle) { if (handle != IntPtr.Zero) CloseHandle(handle); }

    [DllImport("dcomp.dll", ExactSpelling = true)]
    private static extern int CreatePresentationFactory(IntPtr device, in Guid iid, out IntPtr result);
    [DllImport("dcomp.dll", ExactSpelling = true)]
    private static extern int DCompositionCreateSurfaceHandle(uint access, IntPtr security, out IntPtr handle);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateEventW(RdpD3DRenderer.Win32SecurityAttributes* security,
        [MarshalAs(UnmanagedType.Bool)] bool manualReset, [MarshalAs(UnmanagedType.Bool)] bool initialState, string name);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetEvent(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
