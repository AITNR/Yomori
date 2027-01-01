using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using PixelFormat = System.Drawing.Imaging.PixelFormat;
using MapFlags = Vortice.Direct3D11.MapFlags;

namespace Yomori.Services;

// A v1 stream owns its entire slot. A buffered group owns one input and creates
// separate reader pairs on the same device. Only the group worker uses the context.
internal sealed class DirectFrameSlot : IDisposable
{
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly ID3D11Texture2D _input, _output;
    private readonly IDXGIKeyedMutex _writer;
    private readonly IDXGIKeyedMutex? _reader;
    private readonly SafeFileHandle _inputHandle;
    private readonly SafeFileHandle? _outputHandle;
    private readonly bool _buffered;
    private readonly Texture2DDescription _description;
    private ID3D11Texture2D? _publishingTexture;
    private readonly string _channel;
    private readonly IntPtr _pixels;
    private readonly int _width, _height;
    internal DirectFrameLayout Layout { get; }
    private readonly Vortice.Mathematics.Box? _sourceBox;
    private static long _reserved;
    private int _disposed;
    internal string Target { get; } = @"Global\YomoriFrame_" + Guid.NewGuid().ToString("N");
    internal string Resource { get; } = @"Local\YomoriRead_" + Guid.NewGuid().ToString("N");

    internal DirectFrameSlot(long luid, int width, int height, string user, string format, int[]? crop, string channel, bool video = false)
    {
        _channel = channel;
        bool publisher = format == "publisher-d3d11";
        bool buffered = publisher || format == "buffered-d3d11";
        Layout = DirectFrameLayout.Create(width, height, buffered ? "d3d11" : format, crop);
        _buffered = buffered;
        if (buffered) Layout = Layout with { Budget = publisher ? 0 : checked(4L * width * height) };
        (_width, _height) = (Layout.Width, Layout.Height);
        if (width != _width || height != _height)
            _sourceBox = new Vortice.Mathematics.Box(Layout.X, Layout.Y, 0, Layout.X + _width, Layout.Y + _height, 1);
        var bytes = checked(width * height * 4);
        var total = Interlocked.Add(ref _reserved, Layout.Budget);
        var stage = "frame-slot.reserve";
        try
        {
            if (total > 256L * 1024 * 1024) throw new InvalidOperationException("显存取帧缓冲区预算已满");
            stage = "frame-slot.create-device";
            _device = CreateDevice(luid, video);
            _context = _device.ImmediateContext;
            var desc = new Texture2DDescription
            {
                Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource,
                MiscFlags = ResourceOptionFlags.SharedNTHandle | ResourceOptionFlags.SharedKeyedMutex,
            };
            _description = desc;
            if (publisher)
            {
                // The publishing run owns its inputs. Reservation alone has no input textures.
                _output = _input = null!;
                _writer = null!;
                _inputHandle = null!;
                return;
            }
            stage = "frame-slot.create-input-texture";
            _input = _device.CreateTexture2D(desc);
            stage = "frame-slot.query-input-mutex";
            _writer = _input.QueryInterface<IDXGIKeyedMutex>();
            stage = "frame-slot.share-input";
            _inputHandle = Share(_input, Target, DirectGpuControlBlock.TryResolveUserSid(user, _channel), false);
            if (buffered) { _output = _input; return; }
            stage = "frame-slot.read-controller-identity";
            using var me = WindowsIdentity.GetCurrent();
            if (format == "d3d11")
            {
                // Expose only the validated copy, never the producer's writable handle.
                stage = "frame-slot.create-output-texture";
                _output = _device.CreateTexture2D(desc);
                stage = "frame-slot.query-output-mutex";
                _reader = _output.QueryInterface<IDXGIKeyedMutex>();
                stage = "frame-slot.share-output";
                _outputHandle = Share(_output, Resource, me.User?.Value, true);
            }
            else
            {
                desc.Width = (uint)_width;
                desc.Height = (uint)_height;
                desc.MiscFlags = 0;
                desc.BindFlags = 0;
                desc.Usage = ResourceUsage.Staging;
                desc.CPUAccessFlags = CpuAccessFlags.Read;
                stage = "frame-slot.create-staging-texture";
                _output = _device.CreateTexture2D(desc);
                if (format == "bgra8")
                {
                    stage = "frame-slot.create-mapping-acl";
                    if (!DirectGpuControlBlock.TryCreateSecurityDescriptorForSid(me.User?.Value, out var sd, out var aclError, true))
                        throw new Win32Exception(aclError, "无法建立只读帧 ACL");
                    try
                    {
                        var sa = new SharedTextureHandle.Win32SecurityAttributes {
                            nLength = (uint)Marshal.SizeOf<SharedTextureHandle.Win32SecurityAttributes>(), lpSecurityDescriptor = sd };
                        stage = "frame-slot.create-file-mapping";
                        _outputHandle = CreateFileMappingW(new IntPtr(-1), ref sa, 4, 0, (uint)bytes + 16, Resource);
                        var mappingError = Marshal.GetLastPInvokeError();
                        if (_outputHandle.IsInvalid || mappingError == 183) // ERROR_ALREADY_EXISTS
                            throw new Win32Exception(mappingError, "无法独占创建只读帧映射");
                        stage = "frame-slot.map-view";
                        _pixels = MapViewOfFile(_outputHandle, 2, 0, 0, (nuint)(bytes + 16));
                        if (_pixels == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastPInvokeError(), "帧映射失败");
                    }
                    finally { DirectGpuControlBlock.FreeSecurityDescriptor(sd, _channel); }
                }
            }
        }
        catch (Exception error)
        {
            FailureLog.Write(stage, error, _channel);
            ReleaseResources();
            throw;
        }
    }

    private ID3D11Device CreateDevice(long luid, bool video)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint i = 0; ; i++)
        {
            var enumerate = factory.EnumAdapters1(i, out var candidate);
            if (enumerate.Code == unchecked((int)0x887A0002)) break; // DXGI_ERROR_NOT_FOUND
            if (enumerate.Failure) throw new COMException("DXGI 枚举适配器失败", enumerate.Code);
            using var candidateLease = candidate;
            var adapter = candidateLease.Description1;
            if ((((long)adapter.Luid.HighPart << 32) | (uint)adapter.Luid.LowPart) != luid ||
                ((uint)adapter.Flags & 2) != 0) continue;
            var flags = DeviceCreationFlags.BgraSupport | (video ? (DeviceCreationFlags)0x800 : 0); // D3D11_CREATE_DEVICE_VIDEO_SUPPORT
            var hr = D3D11.D3D11CreateDevice(candidateLease, DriverType.Unknown, flags,
                new[] { FeatureLevel.Level_11_0, FeatureLevel.Level_10_1 }, out ID3D11Device? device);
            if (hr.Success && device != null) return device;
            Exception? cleanup = null;
            DisposeResource(device, "frame-slot.dispose-rejected-device", ref cleanup);
            if (hr.Failure) throw new COMException("D3D11 创建设备失败", hr.Code);
            throw new InvalidOperationException("D3D11 未返回设备");
        }
        throw new InvalidOperationException("找不到与代理匹配的硬件显卡");
    }

    private SafeFileHandle Share(ID3D11Texture2D texture, string name, string? sid, bool readOnly)
    {
        if (!DirectGpuControlBlock.TryCreateSecurityDescriptorForSid(sid, out var sd, out var error, readOnly))
            throw new Win32Exception(error, "无法建立共享纹理 ACL");
        try { return new SafeFileHandle(SharedTextureHandle.CreateNamedTextureHandle(texture, name, sd, readOnly), true); }
        finally { DirectGpuControlBlock.FreeSecurityDescriptor(sd, _channel); }
    }

    internal FrameTimings? Timings { get; set; }

    private unsafe bool Transfer(string stage, IDXGIKeyedMutex mutex, ulong from, ulong to, Action action, uint timeout = 250)
    {
        var obj = mutex.NativePointer;
        var table = *(IntPtr**)obj;
        var acquire = (delegate* unmanaged[Stdcall]<IntPtr, ulong, uint, int>)table[8];
        var release = (delegate* unmanaged[Stdcall]<IntPtr, ulong, int>)table[9];
        // Buffered return checks run concurrently with the producer. The timing
        // accumulator is per-producer, so don't mutate it from the reader thread.
        int acquired;
        using (new FrameTimings.Span(_buffered ? null : Timings, FrameTimings.Stage.Mutex))
            acquired = acquire(obj, from, timeout);
        if (timeout == 0 && acquired == 258) return false; // WAIT_TIMEOUT, no ownership transfer
        if (acquired != 0)
        {
            FailureLog.Write(stage + ".acquire", correlation: _channel, code: acquired);
            throw new COMException("显存槽超时或所有者异常退出", acquired);
        }
        var completed = false;
        try
        {
            action();
            completed = true;
        }
        finally
        {
            var released = release(obj, to);
            GC.KeepAlive(mutex);
            if (released != 0)
            {
                FailureLog.Write(stage + ".release", correlation: _channel, code: released);
                if (completed) throw new COMException("无法归还显存槽", released);
            }
        }
        return true;
    }

    // For a local subscriber, never expose the producer's writable texture to the encoder.
    // Hold the reader key until the synchronous encoder has finished using the resource.
    internal void ConsumeReadOnly(string resource, Action<IntPtr> encode)
    {
        const string prefix = @"Local\YomoriRead_";
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (!_buffered || _input != null || !resource.StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(resource.AsSpan(prefix.Length), "N", out var id) || id == Guid.Empty ||
            resource != prefix + id.ToString("N")) throw new InvalidDataException();
        using var device = _device.QueryInterface<ID3D11Device1>();
        using var texture = device.OpenSharedResourceByName<ID3D11Texture2D>(resource, Vortice.Direct3D11.SharedResourceFlags.Read);
        var desc = texture.Description;
        if (desc.Width != _description.Width || desc.Height != _description.Height || desc.Format != _description.Format ||
            desc.ArraySize != 1 || desc.MipLevels != 1 || desc.SampleDescription.Count != 1 ||
            !desc.MiscFlags.HasFlag(ResourceOptionFlags.SharedKeyedMutex)) throw new InvalidDataException();
        using var mutex = texture.QueryInterface<IDXGIKeyedMutex>();
        Transfer("frame-slot.read-only-video", mutex, 1, 0, () => encode(texture.NativePointer));
    }

    private int _publishingThread;
    internal void WithInput(Action publish)
    {
        if (!_buffered) throw new InvalidOperationException();
        Transfer("frame-slot.buffered-input", _writer, 1, 0, () =>
        {
            _publishingThread = Environment.CurrentManagedThreadId;
            try { publish(); }
            finally { _publishingThread = 0; }
        });
    }

    internal BufferedPair CreatePair() => new(this);

    internal sealed class BufferedPair : IDisposable
    {
        private readonly DirectFrameSlot _owner;
        private readonly ID3D11Texture2D[] _textures = new ID3D11Texture2D[2];
        private readonly IDXGIKeyedMutex[] _mutexes = new IDXGIKeyedMutex[2];
        private readonly SafeFileHandle[] _handles = new SafeFileHandle[2];
        private readonly string[] _names = new string[2];
        private long _bytes;
        private readonly bool _inputs;

        internal BufferedPair(DirectFrameSlot owner, string? producerSid = null)
        {
            if (!owner._buffered) throw new InvalidOperationException();
            _owner = owner;
            _inputs = producerSid != null;
            _bytes = checked(8L * owner._width * owner._height);
            var total = Interlocked.Add(ref _reserved, _bytes);
            var stage = "frame-slot.reserve-reader-pair";
            try
            {
                if (total > 256L * 1024 * 1024) throw new InvalidOperationException("显存取帧缓冲区预算已满");
                stage = "frame-slot.read-pair-identity";
                using var me = WindowsIdentity.GetCurrent();
                for (int i = 0; i < 2; i++)
                {
                    _names[i] = (_inputs ? @"Global\YomoriFrame_" : @"Local\YomoriRead_") + Guid.NewGuid().ToString("N");
                    stage = "frame-slot.create-pair-texture";
                    _textures[i] = owner._device.CreateTexture2D(owner._description);
                    stage = "frame-slot.query-pair-mutex";
                    _mutexes[i] = _textures[i].QueryInterface<IDXGIKeyedMutex>();
                    stage = "frame-slot.share-pair-texture";
                    _handles[i] = owner.Share(_textures[i], _names[i], producerSid ?? me.User?.Value, !_inputs);
                }
            }
            catch (Exception error)
            {
                FailureLog.Write(stage, error, owner._channel);
                ReleaseResources();
                throw;
            }
        }

        internal string Resource(int index) => _names[index];
        internal void Consume(int index, Action publish)
        {
            if (!_inputs) throw new InvalidOperationException();
            _owner.Transfer("frame-slot.consume-video", _mutexes[index], 1, 0, () =>
            {
                _owner._publishingThread = Environment.CurrentManagedThreadId;
                _owner._publishingTexture = _textures[index];
                try { publish(); }
                finally { _owner._publishingTexture = null; _owner._publishingThread = 0; }
            });
        }
        internal bool Copy(int index, bool reclaim, bool video)
        {
            if (_inputs || _owner._publishingThread != Environment.CurrentManagedThreadId) throw new InvalidOperationException();
            return _owner.Transfer("frame-slot.copy-to-pair", _mutexes[index], reclaim ? 1UL : 0UL, 1, () =>
            {
                _owner._context.CopyResource(_textures[index], _owner._publishingTexture ?? _owner._input);
                _owner._context.Flush();
            }, video ? 0u : 5u);
        }

        internal void Returned(int index) => _owner.Transfer("frame-slot.return-pair", _mutexes[index], 0, 0, static () => { });

        public void Dispose()
        {
            if (ReleaseResources() is { } error) ExceptionDispatchInfo.Throw(error);
        }

        private Exception? ReleaseResources()
        {
            var bytes = Interlocked.Exchange(ref _bytes, 0);
            if (bytes == 0) return null;
            Exception? first = null;
            for (int i = 0; i < 2; i++)
            {
                _owner.DisposeResource(_handles[i], "frame-slot.close-pair-handle", ref first);
                _owner.DisposeResource(_mutexes[i], "frame-slot.dispose-pair-mutex", ref first);
                _owner.DisposeResource(_textures[i], "frame-slot.dispose-pair-texture", ref first);
            }
            Interlocked.Add(ref _reserved, -bytes);
            return first;
        }
    }

    internal void CheckReturned()
    {
        // A control-plane acknowledgement alone cannot prove GPU work finished.
        if (_reader != null) Transfer("frame-slot.return-output", _reader, 0, 0, static () => { });
    }

    internal void WithVideoTexture(Action<IntPtr> consume) => WithInput(() => consume(_input.NativePointer));

    internal unsafe string Deliver(long sourceSeq, int maxWidth)
    {
        if (_buffered) throw new InvalidOperationException();
        void Copy()
        {
            using var submit = new FrameTimings.Span(Timings, FrameTimings.Stage.Submit);
            if (_sourceBox is { } box) _context.CopySubresourceRegion(_output, 0, 0, 0, 0, _input, 0, box);
            else _context.CopyResource(_output, _input);
            _context.Flush();
        }
        if (_reader != null)
        {
            Transfer("frame-slot.deliver-output", _reader, 0, 1, () => Transfer("frame-slot.copy-input", _writer, 1, 0, Copy));
            return string.Empty;
        }
        Transfer("frame-slot.copy-input", _writer, 1, 0, Copy);
        Vortice.Direct3D11.MappedSubresource mapped;
        try
        {
            using var timing = new FrameTimings.Span(Timings, FrameTimings.Stage.Map);
            mapped = _context.Map(_output, 0, MapMode.Read, MapFlags.None);
        }
        catch (Exception error)
        {
            FailureLog.Write("frame-slot.map-staging-texture", error, _channel);
            throw;
        }
        var stage = "frame-slot.readback-geometry";
        var readbackFailed = false;
        try
        {
            int stride = checked((int)mapped.RowPitch), rowBytes = _width * 4;
            if (mapped.DataPointer == IntPtr.Zero || stride < rowBytes) throw new InvalidOperationException("无效的显存行距");
            if (_pixels != IntPtr.Zero)
            {
                stage = "frame-slot.readback-shared-rows";
                using var rows = new FrameTimings.Span(Timings, FrameTimings.Stage.Rows);
                var start = (byte*)_pixels;
                var end = start + 8 + checked(rowBytes * _height);
                Volatile.Write(ref *(long*)start, 0L);
                Thread.MemoryBarrier();
                for (int row = 0; row < _height; row++)
                    Buffer.MemoryCopy((byte*)mapped.DataPointer + checked(row * stride), start + 8 + row * rowBytes, rowBytes, rowBytes);
                System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(new Span<byte>(end, 8), sourceSeq);
                Volatile.Write(ref *(long*)start, sourceSeq);
                return string.Empty;
            }
            stage = "frame-slot.encode-png";
            using var image = new Bitmap(_width, _height, stride, PixelFormat.Format32bppRgb, mapped.DataPointer);
            var (width, height) = Layout.Scaled(maxWidth);
            using var scaled = width == _width ? null : new Bitmap(image, width, height);
            using var png = new MemoryStream();
            (scaled ?? image).Save(png, ImageFormat.Png);
            if (png.Length > (AgentProtocol.MaxShotLineBytes - 1024) / 4 * 3)
                throw new InvalidOperationException("PNG 超过协议上限，请缩小截取区域");
            return Convert.ToBase64String(png.GetBuffer(), 0, checked((int)png.Length));
        }
        catch (Exception error)
        {
            readbackFailed = true;
            FailureLog.Write(stage, error, _channel);
            throw;
        }
        finally
        {
            try { _context.Unmap(_output, 0); }
            catch (Exception error)
            {
                FailureLog.Write("frame-slot.unmap-staging-texture", error, _channel);
                if (!readbackFailed) throw;
            }
        }
    }

    public void Dispose()
    {
        if (ReleaseResources() is { } error) ExceptionDispatchInfo.Throw(error);
    }

    private Exception? ReleaseResources()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return null;
        Exception? first = null;
        if (_pixels != IntPtr.Zero && !UnmapViewOfFile(_pixels))
            FailureLog.Write("frame-slot.unmap-view", correlation: _channel, code: Marshal.GetLastPInvokeError());
        DisposeResource(_outputHandle, "frame-slot.close-output-handle", ref first);
        DisposeResource(_inputHandle, "frame-slot.close-input-handle", ref first);
        DisposeResource(_reader, "frame-slot.dispose-output-mutex", ref first);
        DisposeResource(_writer, "frame-slot.dispose-input-mutex", ref first);
        if (!ReferenceEquals(_output, _input)) DisposeResource(_output, "frame-slot.dispose-output-texture", ref first);
        DisposeResource(_input, "frame-slot.dispose-input-texture", ref first);
        DisposeResource(_context, "frame-slot.dispose-context", ref first);
        DisposeResource(_device, "frame-slot.dispose-device", ref first);
        Interlocked.Add(ref _reserved, -Layout.Budget);
        return first;
    }

    private void DisposeResource(IDisposable? resource, string stage, ref Exception? first)
    {
        try { resource?.Dispose(); }
        catch (Exception error)
        {
            first ??= error;
            FailureLog.Write(stage, error, _channel);
        }
    }

    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileMappingW(IntPtr file, ref SharedTextureHandle.Win32SecurityAttributes security,
        uint protect, uint high, uint low, string name);
    [DllImport("kernel32", SetLastError = true)]
    private static extern IntPtr MapViewOfFile(SafeFileHandle handle, uint access, uint high, uint low, nuint bytes);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool UnmapViewOfFile(IntPtr address);
}
