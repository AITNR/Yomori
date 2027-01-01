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
        public long OwnershipEpoch;
        public long SubmittedAt;
    }

    private readonly Slot[] _slots = { new(), new() };
    internal DirectGpuCadence Cadence { get; } = new();
    internal void PauseCadence()
    {
        Cadence.Pause();
        foreach (var slot in _slots) slot.SubmittedAt = 0;
    }
    private IntPtr _manager, _surface, _handle, _lost;
    private Slot? _ready;
    private Slot? _current;
    private int _next;
    private bool _disposed;
    internal bool ReleaseSucceeded { get; private set; } = true;
    private readonly string? _diagnosticChannelId;
    public IntPtr Handle => _handle;
    public ID3D11Texture2D? CurrentTexture => _current?.Texture;

    public DirectGpuPresentation(ID3D11Device device, uint width, uint height, string name, string? sid,
        string? diagnosticChannelId)
    {
        _diagnosticChannelId = diagnosticChannelId;
        IntPtr factory = IntPtr.Zero;
        IntPtr descriptor = IntPtr.Zero;
        try
        {
            Check(CreatePresentationFactory(device.NativePointer, FactoryId, out factory), "create-factory");
            RequireObject(factory, "create-factory");
            var supported = (delegate* unmanaged[Stdcall]<IntPtr, byte>)Vtbl(factory)[3];
            if (supported(factory) == 0) throw new NotSupportedException("Composition Swapchain");
            _manager = GetObject(factory, 5, "create-manager");
            _lost = GetObject(_manager, 12, "get-lost-event");
            Check(DCompositionCreateSurfaceHandle(3, IntPtr.Zero, out _handle), "create-surface-handle");
            RequireObject(_handle, "create-surface-handle");
            _surface = GetObject(_manager, 4, _handle, "create-surface");
            var alpha = (delegate* unmanaged[Stdcall]<IntPtr, uint, int>)Vtbl(_surface)[6];
            Check(alpha(_surface, 3), "set-alpha-mode"); // DXGI_ALPHA_MODE_IGNORE
            int* rect = stackalloc int[] { 0, 0, checked((int)width), checked((int)height) };
            var sourceRect = (delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Vtbl(_surface)[7];
            Check(sourceRect(_surface, rect), "set-source-rect");

            if (!DirectGpuControlBlock.TryCreateSecurityDescriptorForSid(sid, out descriptor, out var error))
            {
                Report("create-security-descriptor", error);
                throw new Win32Exception(error, $"共享显存 ACL 创建失败 ({error})");
            }
            var attributes = new SharedTextureHandle.Win32SecurityAttributes
            {
                nLength = (uint)sizeof(SharedTextureHandle.Win32SecurityAttributes),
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
                slot.Buffer = GetObject(_manager, 3, slot.Texture.NativePointer, "add-buffer");
                slot.Available = GetObject(slot.Buffer, 3, "get-available-event");
                slot.Ready = CreateSlotEvent(&attributes, $"{name}_ready{i}", false);
                slot.Writable = CreateSlotEvent(&attributes, $"{name}_write{i}", true);
            }
        }
        catch
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.direct-gpu-presentatio.direct-gpu-presenta.1a8401f6", handledRoute: true);
            Dispose();
            throw;
        }
        finally
        {
            Release(factory, "release-factory");
            DirectGpuControlBlock.FreeSecurityDescriptor(descriptor, _diagnosticChannelId);
        }
    }

    public ID3D11Texture2D? TakeReadyTexture()
    {
        if (Signaled(_lost, "wait-manager-lost"))
        {
            Report("manager-lost");
            throw new InvalidOperationException("Presentation manager lost");
        }
        foreach (var slot in _slots)
        {
            if (slot.Submitted && Signaled(slot.Available, "wait-slot-available"))
            {
                if (ReferenceEquals(_current, slot)) _current = null;
                Return(slot);
            }
        }
        for (int i = 0; _ready is null && i < _slots.Length; i++)
        {
            int index = (_next + i) % _slots.Length;
            if (Signaled(_slots[index].Ready, "wait-slot-ready"))
            {
                _ready = _slots[index];
                _next = (index + 1) % _slots.Length;
            }
        }
        if (_ready == null) Cadence.Empty(_slots[0].Submitted && _slots[1].Submitted);
        return _ready?.Texture;
    }

    // If an opportunistic readback was not ready before the slot was returned, discard it.
    internal Func<bool>? CaptureReadyOwnership()
    {
        if (_ready is not { } slot) return null;
        var epoch = slot.OwnershipEpoch;
        return () => !_disposed && epoch == slot.OwnershipEpoch &&
            (slot.Submitted || ReferenceEquals(_ready, slot));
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
        Check(setBuffer(_surface, slot.Buffer), "set-buffer");
        var present = (delegate* unmanaged[Stdcall]<IntPtr, int>)Vtbl(_manager)[9];
        Check(present(_manager), "present");
        slot.Submitted = true;
        slot.SubmittedAt = Cadence.Submitted();
        _current = slot;
        _ready = null;
    }

    private void Return(Slot slot)
    {
        slot.OwnershipEpoch++;
        if (!SetEvent(slot.Writable))
        {
            var error = Marshal.GetLastPInvokeError();
            Report("return-slot", error);
            throw new Win32Exception(error);
        }
        if (slot.Submitted) Cadence.Returned(slot.SubmittedAt);
        slot.SubmittedAt = 0;
        slot.Submitted = false;
    }

    private bool Signaled(IntPtr handle, string stage)
    {
        var result = WaitForSingleObject(handle, 0);
        if (result == 0) return true;
        if (result == 258) return false;
        if (result == uint.MaxValue)
        {
            var error = Marshal.GetLastPInvokeError();
            Report(stage, error);
            throw new Win32Exception(error);
        }
        Report(stage + "-unexpected-status", unchecked((int)result));
        throw new InvalidOperationException($"Unexpected wait status: 0x{result:X8}");
    }

    private IntPtr CreateSlotEvent(SharedTextureHandle.Win32SecurityAttributes* attributes, string name, bool signaled)
    {
        var handle = CreateEventW(attributes, false, signaled, name);
        int error = Marshal.GetLastWin32Error();
        if (handle != IntPtr.Zero && error != 183) return handle;
        Report(signaled ? "create-writable-event" : "create-ready-event", error);
        Close(handle, "close-rejected-event");
        throw new Win32Exception(error);
    }

    private static IntPtr* Vtbl(IntPtr instance) => *(IntPtr**)instance;
    private IntPtr GetObject(IntPtr instance, int index, string method)
    {
        IntPtr result;
        var call = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Vtbl(instance)[index];
        Check(call(instance, &result), method);
        return RequireObject(result, method);
    }

    private IntPtr GetObject(IntPtr instance, int index, IntPtr argument, string method)
    {
        IntPtr result;
        var call = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Vtbl(instance)[index];
        Check(call(instance, argument, &result), method);
        return RequireObject(result, method);
    }

    private IntPtr RequireObject(IntPtr value, string method)
    {
        if (value != IntPtr.Zero) return value;
        Report(method + "-empty");
        throw new InvalidOperationException($"{method} returned a null pointer.");
    }

    private void Check(int hr, string method)
    {
        if (hr >= 0) return;
        Report(method, hr);
        throw new COMException($"{method}: 0x{hr:X8}", hr);
    }

    private void Report(string stage, int? code = null, Exception? error = null)
    {
        FailureLog.Write("direct-presentation." + stage, error, _diagnosticChannelId, code);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Cadence.Pause();
        Release(_surface, "release-surface");
        Release(_manager, "release-manager");
        Close(_lost, "close-lost-event");
        Close(_handle, "close-surface-handle");
        foreach (var slot in _slots)
        {
            Release(slot.Buffer, "release-buffer");
            Close(slot.Available, "close-available-event");
            Close(slot.Ready, "close-ready-event");
            Close(slot.Writable, "close-writable-event");
            Close(slot.Handle, "close-texture-handle");
            try { slot.Texture?.Dispose(); }
            catch (Exception ex) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.direct-gpu-presentatio.dispose.0ef6722d", handledRoute: true);
                ReleaseSucceeded = false;
                Report("release-texture", error: ex);
            }
        }
    }

    private void Release(IntPtr ptr, string stage)
    {
        if (ptr == IntPtr.Zero) return;
        try { Marshal.Release(ptr); }
        catch (Exception error) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.direct-gpu-presentatio.release.72d187dc", handledRoute: true);
            ReleaseSucceeded = false;
            Report(stage, error: error);
        }
    }

    private void Close(IntPtr handle, string stage)
    {
        if (handle != IntPtr.Zero && !CloseHandle(handle))
        {
            ReleaseSucceeded = false;
            Report(stage, Marshal.GetLastPInvokeError());
        }
    }

    [DllImport("dcomp.dll", ExactSpelling = true)]
    private static extern int CreatePresentationFactory(IntPtr device, in Guid iid, out IntPtr result);
    [DllImport("dcomp.dll", ExactSpelling = true)]
    private static extern int DCompositionCreateSurfaceHandle(uint access, IntPtr security, out IntPtr handle);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateEventW(SharedTextureHandle.Win32SecurityAttributes* security,
        [MarshalAs(UnmanagedType.Bool)] bool manualReset, [MarshalAs(UnmanagedType.Bool)] bool initialState, string name);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetEvent(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
