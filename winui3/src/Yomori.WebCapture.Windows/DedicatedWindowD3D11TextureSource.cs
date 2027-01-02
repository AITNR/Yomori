using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace Yomori.WebCapture;

// This source must be constructed in the selected target session. It creates its own
// hardware D3D11 device and obtains a GraphicsCaptureItem only from the validated HWND.
// The free-threaded WGC producer continually replaces one private pending frame. A read
// swaps it with the other private texture, which stays untouched until the next read.
// DedicatedWindowH264FrameSource serializes reads and release around synchronous Encode.
public sealed class DedicatedWindowD3D11TextureSource : IWebCaptureTextureSource
{
    public const long MinimumFrameIntervalMicroseconds = 33_333;

    private const int PoolSize = 2;
    private const uint D3D11CreateDeviceVideoSupport = 0x800;
    private static readonly Guid GraphicsCaptureItemIid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid GraphicsCaptureItemInteropIid = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid DxgiInterfaceAccessIid = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    private static readonly Guid Texture2DIid = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");

    private readonly DedicatedWindowCaptureRequest _target;
    private readonly WebCaptureClock _clock;
    private readonly CancellationTokenSource _lost = new();
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly object _stateGate = new();
    private readonly object _frameGate = new();
    private TaskCompletionSource _frameReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDirect3DDevice? _captureDevice;
    private GraphicsCaptureItem? _item;
    private Direct3D11CaptureFramePool? _pool;
    private GraphicsCaptureSession? _session;
    private ID3D11Texture2D? _pendingTexture;
    private ID3D11Texture2D? _encoderTexture;
    private CaptureTimestamp? _pendingStamp;
    private Timer? _windowWatch;
    private long _lastOutputMicroseconds = -1;
    private long _lastFrameRelativeTicks = -1;
    private bool _opened;
    private bool _released;
    private Task<bool>? _releaseTask;

    public DedicatedWindowD3D11TextureSource(DedicatedWindowCaptureRequest target, WebCaptureClock clock)
    {
        if (!WebCaptureValidation.IsValidWindow(target))
            throw new ArgumentException("Invalid dedicated window.", nameof(target));
        _target = target;
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public CancellationToken Lost => _lost.Token;

    public async Task<bool> OpenAsync(CancellationToken stopped)
    {
        if (stopped.IsCancellationRequested || !IsCurrentTarget() || IsReleased()) return false;

        using var operationCancellation = CreateOperationCancellation(stopped);
        var entered = false;
        var releaseAfterOperation = false;
        try
        {
            try
            {
                await _operationGate.WaitAsync(operationCancellation.Token).ConfigureAwait(false);
                entered = true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }

            lock (_stateGate)
            {
                if (_released) return false;
                if (_opened) return true;
            }

            try
            {
                if (operationCancellation.Token.IsCancellationRequested ||
                    !GraphicsCaptureSession.IsSupported() || !IsCurrentTarget())
                {
                    releaseAfterOperation = true;
                    return false;
                }

                _device = CreateHardwareDevice();
                _context = _device.ImmediateContext;
                // WGC may copy on its worker while the encoder uses this immediate context.
                using (var sync = _context.QueryInterface<ID3D11Multithread>())
                    sync.SetMultithreadProtected(true);
                _captureDevice = WrapDevice(_device);
                VerifyWindowIdentity();
                _item = CreateItemForWindow(new nint(_target.Hwnd));
                if (_item.Size.Width != _target.Width || _item.Size.Height != _target.Height)
                    throw new InvalidOperationException("Window capture size changed without a new target generation.");
                _pendingTexture = CreateOwnedTexture(_device, _target.Width, _target.Height);
                _encoderTexture = CreateOwnedTexture(_device, _target.Width, _target.Height);

                _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                    _captureDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, PoolSize, _item.Size);
                _session = _pool.CreateCaptureSession(_item);
                TryDisableCursorCapture(_session);
                _item.Closed += OnItemClosed;
                _pool.FrameArrived += OnFrameArrived;
                _session.StartCapture();

                if (operationCancellation.Token.IsCancellationRequested || !IsCurrentTarget())
                {
                    releaseAfterOperation = true;
                    return false;
                }

                // Closed can be delayed when the consumer is idle. Check the selected
                // HWND without acquiring frames or sending messages to its UI thread.
                _windowWatch = new Timer(_ =>
                {
                    if (_target.Invalidated.IsCancellationRequested || !MatchesWindow()) Invalidate();
                }, null, 250, 250);
                lock (_stateGate)
                {
                    if (_released || operationCancellation.IsCancellationRequested)
                    {
                        releaseAfterOperation = true;
                        return false;
                    }
                    _opened = true;
                }
                return true;
            }
            catch
            {
                releaseAfterOperation = true;
                return false;
            }
        }
        finally
        {
            if (entered) _operationGate.Release();
            if (releaseAfterOperation) await ReleaseAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask<DedicatedWindowTexture?> ReadLatestAsync(CancellationToken stopped)
    {
        if (stopped.IsCancellationRequested || !IsOpenAndCurrent()) return null;
        using var operationCancellation = CreateOperationCancellation(stopped);
        var entered = false;
        try
        {
            try
            {
                await _operationGate.WaitAsync(operationCancellation.Token).ConfigureAwait(false);
                entered = true;
            }
            catch (OperationCanceledException)
            {
                return null;
            }

            while (IsOpenAndCurrent() && !operationCancellation.Token.IsCancellationRequested)
            {
                await WaitForNextAllowedTimestampAsync(operationCancellation.Token).ConfigureAwait(false);
                Task ready;
                lock (_frameGate) ready = _frameReady.Task;
                await ready.WaitAsync(operationCancellation.Token).ConfigureAwait(false);
                if (!IsOpenAndCurrent()) return null;
                CaptureTimestamp stamp;
                lock (_frameGate)
                {
                    if (operationCancellation.IsCancellationRequested) return null;
                    // A frame can already be queued while its callback is waiting for this lock.
                    DrainLatest();
                    _frameReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (_pendingStamp is not { } latest ||
                        !IsFrameTimestampAllowed(_lastOutputMicroseconds, latest.Microseconds)) continue;
                    stamp = latest;
                    _pendingStamp = null;
                    (_encoderTexture, _pendingTexture) = (_pendingTexture, _encoderTexture);
                }

                if (!IsOpenAndCurrent() || operationCancellation.IsCancellationRequested || _encoderTexture is null) return null;

                _lastOutputMicroseconds = stamp.Microseconds;
                return new DedicatedWindowTexture(_encoderTexture.NativePointer, _target.Workspace, _target.HostEpoch,
                    _target.GraphicsInstance, _target.Channel, _target.Title, _target.Hwnd, _target.ProcessId,
                    _target.SessionId, _target.ProcessCreatedUtcTicks, _target.TargetGeneration,
                    _target.Width, _target.Height, stamp.Ticks, stamp.Microseconds, stamp.Frequency, true);
            }

            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            Invalidate();
            return null;
        }
        finally
        {
            if (entered) _operationGate.Release();
        }
    }

    public Task<bool> ReleaseAsync()
    {
        TaskCompletionSource<bool> completion;
        lock (_stateGate)
        {
            if (_releaseTask is not null) return _releaseTask;
            _released = true;
            completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _releaseTask = completion.Task;
        }

        Invalidate();
        _ = CompleteReleaseAsync(completion);
        return completion.Task;
    }

    public async ValueTask DisposeAsync() => await ReleaseAsync().ConfigureAwait(false);

    public static bool IsAcceptableTextureDescription(Texture2DDescription description, int width, int height) =>
        HasCaptureLayout(description, width, height) && description.MiscFlags == ResourceOptionFlags.None;

    private static bool HasCaptureLayout(Texture2DDescription description, int width, int height) =>
        description.Width == width && description.Height == height && description.MipLevels == 1 &&
        description.ArraySize == 1 && description.Format == Format.B8G8R8A8_UNorm &&
        description.SampleDescription.Count == 1 && description.SampleDescription.Quality == 0 &&
        description.Usage == ResourceUsage.Default && description.CPUAccessFlags == CpuAccessFlags.None;

    public static bool IsFrameTimestampAllowed(long previousMicroseconds, long currentMicroseconds) =>
        currentMicroseconds >= 0 && (previousMicroseconds < 0 ||
            currentMicroseconds - previousMicroseconds >= MinimumFrameIntervalMicroseconds);

    public static bool TryMapSystemRelativeTimestamp(long systemRelativeTicks, long clockOriginTicks,
        long clockFrequency, long nowTicks, out CaptureTimestamp timestamp)
    {
        timestamp = default;
        if (systemRelativeTicks <= 0 || clockOriginTicks <= 0 || clockFrequency <= 0 || nowTicks < clockOriginTicks)
            return false;
        try
        {
            var mappedTicks = checked((long)((decimal)systemRelativeTicks * clockFrequency / TimeSpan.TicksPerSecond));
            if (mappedTicks < clockOriginTicks || mappedTicks > nowTicks) return false;
            var microseconds = checked((long)((decimal)(mappedTicks - clockOriginTicks) * 1_000_000m /
                clockFrequency));
            timestamp = new(mappedTicks, microseconds, clockFrequency);
            return true;
        }
        catch (OverflowException) { return false; }
    }

    private async Task CompleteReleaseAsync(TaskCompletionSource<bool> completion)
    {
        var released = true;
        try
        {
            await _operationGate.WaitAsync().ConfigureAwait(false);
            try
            {
                try { if (_windowWatch != null) await _windowWatch.DisposeAsync().ConfigureAwait(false); }
                catch { released = false; }
                _windowWatch = null;
                released &= DisposeResources();
            }
            catch { released = false; }
            finally { _operationGate.Release(); }
        }
        catch { released = false; }
        completion.TrySetResult(released);
    }

    private async Task WaitForNextAllowedTimestampAsync(CancellationToken stopped)
    {
        if (_lastOutputMicroseconds < 0) return;
        while (true)
        {
            var now = _clock.Sample().Microseconds;
            var remaining = MinimumFrameIntervalMicroseconds - (now - _lastOutputMicroseconds);
            if (remaining <= 0) return;
            await Task.Delay(TimeSpan.FromMilliseconds((remaining + 999) / 1000), stopped).ConfigureAwait(false);
        }
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        try
        {
            if (IsReleased() || _lost.IsCancellationRequested) return;
            VerifyWindowIdentity();
            lock (_frameGate)
            {
                if (_pool is null || _lost.IsCancellationRequested) return;
                DrainLatest();
                if (_pendingStamp.HasValue) _frameReady.TrySetResult();
            }
        }
        catch { Invalidate(); }
    }

    // Both callers hold _frameGate. Never wait for the consumer with a pool frame checked out.
    private void DrainLatest()
    {
        for (var i = 0; i < PoolSize; i++)
        {
            if (_lost.IsCancellationRequested || _target.Invalidated.IsCancellationRequested) break;
            using var frame = _pool!.TryGetNextFrame();
            if (frame is null) break;
            if (frame.ContentSize.Width != _target.Width || frame.ContentSize.Height != _target.Height)
                throw new InvalidDataException("Window capture size changed.");

            var relativeTicks = frame.SystemRelativeTime.Ticks;
            if (relativeTicks <= _lastFrameRelativeTicks) continue;
            using var candidate = GetTexture(frame.Surface);
            if (!IsPoolCopySource(candidate) || _pendingTexture is null || _context is null)
                throw new InvalidDataException("Invalid WGC copy source.");

            var stamp = MapCaptureTimestamp(relativeTicks);
            _context.CopyResource(_pendingTexture, candidate);
            _context.Flush();
            _lastFrameRelativeTicks = relativeTicks;
            _pendingStamp = stamp;
        }
    }

    private bool IsPoolCopySource(ID3D11Texture2D texture)
    {
        // WGC can mark its own render target Shared | SharedNTHandle. Only accept that
        // exact layout directly from this pool, on this device, for the duration of CopyResource.
        // Never open a shared handle or pass a pool surface to the encoder.
        var d = texture.Description;
        return HasCaptureLayout(d, _target.Width, _target.Height) &&
            (d.MiscFlags == ResourceOptionFlags.None ||
             (d.MiscFlags == (ResourceOptionFlags.Shared | ResourceOptionFlags.SharedNTHandle) &&
              d.BindFlags == (BindFlags.ShaderResource | BindFlags.RenderTarget))) &&
            _device is not null && HasSameComIdentity(GetTextureDevice(texture), _device.NativePointer);
    }

    private static nint GetTextureDevice(ID3D11Texture2D texture)
    {
        unsafe
        {
            var table = *(nint**)texture.NativePointer;
            var getDevice = (delegate* unmanaged[Stdcall]<nint, nint*, void>)table[3];
            nint device = 0;
            getDevice(texture.NativePointer, &device);
            if (device == 0) throw new InvalidOperationException("Texture has no D3D11 owner device.");
            return device;
        }
    }

    private static bool HasSameComIdentity(nint owner, nint expected)
    {
        var unknown = new Guid("00000000-0000-0000-C000-000000000046");
        nint ownerIdentity = 0, expectedIdentity = 0;
        try
        {
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(owner, ref unknown, out ownerIdentity));
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(expected, ref unknown, out expectedIdentity));
            return ownerIdentity == expectedIdentity;
        }
        finally
        {
            if (ownerIdentity != 0) Marshal.Release(ownerIdentity);
            if (expectedIdentity != 0) Marshal.Release(expectedIdentity);
            Marshal.Release(owner);
        }
    }

    private CaptureTimestamp MapCaptureTimestamp(long relativeTicks)
    {
        var now = _clock.Sample();
        if (!TryMapSystemRelativeTimestamp(relativeTicks, _clock.OriginTicks, now.Frequency, now.Ticks, out var stamp))
            throw new InvalidDataException("Capture timestamp is outside the live clock.");
        return stamp;
    }

    private bool MatchesWindow()
    {
        var hwnd = new nint(_target.Hwnd);
        // Match the same physical frame bounds used by the window selector, even when
        // there is still an old-size frame queued in WGC after a resize.
        const int ExtendedFrameBounds = 9;
        return GetWindowThreadProcessId(hwnd, out var pid) != 0 && pid == _target.ProcessId &&
            DwmGetWindowAttribute(hwnd, ExtendedFrameBounds, out var bounds, 16) == 0 &&
            bounds.Right - bounds.Left == _target.Width && bounds.Bottom - bounds.Top == _target.Height;
    }

    private bool IsCurrentTarget()
    {
        using var current = Process.GetCurrentProcess();
        if (_target.Invalidated.IsCancellationRequested || _lost.IsCancellationRequested ||
            _target.SessionId != current.SessionId || _target.Hwnd <= 0 || !MatchesWindow()) return false;

        try
        {
            using var process = Process.GetProcessById(_target.ProcessId);
            return process.SessionId == _target.SessionId &&
                process.StartTime.ToUniversalTime().Ticks == _target.ProcessCreatedUtcTicks &&
                ReadTitle(new nint(_target.Hwnd)) == _target.Title;
        }
        catch { return false; }
    }

    private void VerifyWindowIdentity()
    {
        if (!IsCurrentTarget()) throw new InvalidOperationException("Target window identity changed.");
    }

    private bool IsOpenAndCurrent()
    {
        lock (_stateGate)
        {
            if (!_opened || _released) return false;
        }
        if (IsCurrentTarget()) return true;
        Invalidate();
        return false;
    }

    private bool IsReleased()
    {
        lock (_stateGate) return _released;
    }

    private void Invalidate()
    {
        try { _lost.Cancel(); }
        catch { }
    }

    private bool DisposeResources()
    {
        bool success = true;
        void Close(IDisposable? resource)
        {
            try { resource?.Dispose(); }
            catch { success = false; }
        }

        try { if (_item is not null) _item.Closed -= OnItemClosed; }
        catch { success = false; }
        var pool = _pool;
        try { if (pool is not null) pool.FrameArrived -= OnFrameArrived; }
        catch { success = false; }
        // Join any in-flight copy and exclude late callbacks before closing WinRT resources.
        // Close outside the lock as WGC may wait for a callback to return.
        lock (_frameGate)
        {
            _pool = null;
            _pendingStamp = null;
        }
        Close(_session);
        Close(pool);
        Close(_pendingTexture);
        Close(_encoderTexture);
        Close(_captureDevice);
        Close(_context);
        Close(_device);
        _session = null;
        _item = null;
        _pendingTexture = null;
        _encoderTexture = null;
        _captureDevice = null;
        _context = null;
        _device = null;
        lock (_stateGate) _opened = false;
        return success;
    }

    private CancellationTokenSource CreateOperationCancellation(CancellationToken stopped) =>
        CancellationTokenSource.CreateLinkedTokenSource(stopped, _lost.Token, _target.Invalidated);

    private void OnItemClosed(GraphicsCaptureItem sender, object args) => Invalidate();

    private static ID3D11Device CreateHardwareDevice()
    {
        var flags = DeviceCreationFlags.BgraSupport | (DeviceCreationFlags)D3D11CreateDeviceVideoSupport;
        var result = D3D11.D3D11CreateDevice(null, DriverType.Hardware, flags,
            [FeatureLevel.Level_11_0, FeatureLevel.Level_10_1], out var device);
        if (result.Failure || device is null) throw new InvalidOperationException("Hardware D3D11 device unavailable.");
        if ((device.CreationFlags & (DeviceCreationFlags)1) != 0)
        {
            device.Dispose();
            throw new InvalidOperationException("Single-threaded D3D11 device is not supported.");
        }
        return device;
    }

    private static IDirect3DDevice WrapDevice(ID3D11Device device)
    {
        using var dxgi = device.QueryInterface<IDXGIDevice>();
        Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out var inspectable));
        try { return MarshalInterface<IDirect3DDevice>.FromAbi(inspectable); }
        finally { Marshal.Release(inspectable); }
    }

    private static ID3D11Texture2D CreateOwnedTexture(ID3D11Device device, int width, int height)
    {
        var texture = device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None,
        });
        try
        {
            if (!IsAcceptableTextureDescription(texture.Description, width, height) ||
                !HasSameComIdentity(GetTextureDevice(texture), device.NativePointer))
                throw new InvalidOperationException("Invalid private capture texture.");
            return texture;
        }
        catch { texture.Dispose(); throw; }
    }

    private static GraphicsCaptureItem CreateItemForWindow(nint hwnd)
    {
        var className = "Windows.Graphics.Capture.GraphicsCaptureItem";
        Marshal.ThrowExceptionForHR(WindowsCreateString(className, className.Length, out var hstring));
        try
        {
            var interopIid = GraphicsCaptureItemInteropIid;
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(hstring, ref interopIid, out var factory));
            try
            {
                unsafe
                {
                    var vtable = *(nint**)factory;
                    var createForWindow = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)vtable[3];
                    nint raw = 0;
                    var itemIid = GraphicsCaptureItemIid;
                    Marshal.ThrowExceptionForHR(createForWindow(factory, hwnd, &itemIid, &raw));
                    try { return GraphicsCaptureItem.FromAbi(raw) ?? throw new InvalidOperationException("Capture item unavailable."); }
                    finally { Marshal.Release(raw); }
                }
            }
            finally { Marshal.Release(factory); }
        }
        finally { WindowsDeleteString(hstring); }
    }

    private static unsafe ID3D11Texture2D GetTexture(IDirect3DSurface surface)
    {
        var surfacePtr = ((IWinRTObject)surface).NativeObject.ThisPtr;
        var accessIid = DxgiInterfaceAccessIid;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(surfacePtr, ref accessIid, out var access));
        try
        {
            var vtable = *(nint**)access;
            nint texture = 0;
            var getInterface = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)vtable[3];
            var textureIid = Texture2DIid;
            Marshal.ThrowExceptionForHR(getInterface(access, &textureIid, &texture));
            try { return new ID3D11Texture2D(texture); }
            catch { Marshal.Release(texture); throw; }
        }
        finally { Marshal.Release(access); }
    }

    private static string ReadTitle(nint hwnd)
    {
        // Read one character beyond the allowed title length. A longer title must never
        // compare equal to a truncated, previously approved prefix.
        var title = new StringBuilder(514);
        return GetWindowTextW(hwnd, title, title.Capacity) > 0 ? title.ToString() : string.Empty;
    }

    private static void TryDisableCursorCapture(GraphicsCaptureSession session)
    {
        try { session.IsCursorCaptureEnabled = false; } catch { }
    }

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint device, out nint captureDevice);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsCreateString([MarshalAs(UnmanagedType.LPWStr)] string sourceString, int length,
        out nint hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(nint hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(nint activatableClassId, ref Guid iid, out nint factory);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out Rect bounds, int bytes);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint hwnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
}
