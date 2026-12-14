using System.Drawing;
using System.Drawing.Imaging;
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
    private readonly IntPtr _pixels;
    private readonly int _width, _height;
    internal DirectFrameLayout Layout { get; }
    private readonly Vortice.Mathematics.Box? _sourceBox;
    private static long _reserved;
    private int _disposed;
    internal string Target { get; } = @"Global\YomoriFrame_" + Guid.NewGuid().ToString("N");
    internal string Resource { get; } = @"Local\YomoriRead_" + Guid.NewGuid().ToString("N");

    internal DirectFrameSlot(long luid, int width, int height, string user, string format, int[]? crop)
    {
        bool buffered = format == "buffered-d3d11";
        Layout = DirectFrameLayout.Create(width, height, buffered ? "d3d11" : format, crop);
        _buffered = buffered;
        if (buffered) Layout = Layout with { Budget = checked(4L * width * height) };
        (_width, _height) = (Layout.Width, Layout.Height);
        if (width != _width || height != _height)
            _sourceBox = new Vortice.Mathematics.Box(Layout.X, Layout.Y, 0, Layout.X + _width, Layout.Y + _height, 1);
        var bytes = checked(width * height * 4);
        var total = Interlocked.Add(ref _reserved, Layout.Budget);
        try
        {
            if (total > 256L * 1024 * 1024) throw new InvalidOperationException("显存取帧缓冲区预算已满");
            _device = CreateDevice(luid);
            _context = _device.ImmediateContext;
            var desc = new Texture2DDescription
            {
                Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource,
                MiscFlags = ResourceOptionFlags.SharedNTHandle | ResourceOptionFlags.SharedKeyedMutex,
            };
            _input = _device.CreateTexture2D(desc);
            _writer = _input.QueryInterface<IDXGIKeyedMutex>();
            _inputHandle = Share(_input, Target, DirectGpuControlBlock.TryResolveUserSid(user), false);
            if (buffered) { _output = _input; return; }
            using var me = WindowsIdentity.GetCurrent();
            if (format == "d3d11")
            {
                // Expose only the validated copy, never the producer's writable handle.
                _output = _device.CreateTexture2D(desc);
                _reader = _output.QueryInterface<IDXGIKeyedMutex>();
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
                _output = _device.CreateTexture2D(desc);
                if (format == "bgra8")
                {
                    if (!DirectGpuControlBlock.TryCreateSecurityDescriptorForSid(me.User?.Value, out var sd, out _, true))
                        throw new InvalidOperationException("无法建立只读帧 ACL");
                    try
                    {
                        var sa = new RdpD3DRenderer.Win32SecurityAttributes {
                            nLength = (uint)Marshal.SizeOf<RdpD3DRenderer.Win32SecurityAttributes>(), lpSecurityDescriptor = sd };
                        _outputHandle = CreateFileMappingW(new IntPtr(-1), ref sa, 4, 0, (uint)bytes + 16, Resource);
                        if (_outputHandle.IsInvalid || Marshal.GetLastWin32Error() == 183)
                            throw new InvalidOperationException("无法独占创建只读帧映射");
                        _pixels = MapViewOfFile(_outputHandle, 2, 0, 0, (nuint)(bytes + 16));
                        if (_pixels == IntPtr.Zero) throw new InvalidOperationException("帧映射失败");
                    }
                    finally { DirectGpuControlBlock.FreeSecurityDescriptor(sd); }
                }
            }
        }
        catch { Dispose(); throw; }
    }

    private static ID3D11Device CreateDevice(long luid)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint i = 0; factory.EnumAdapters1(i, out var candidate).Success; i++)
        using (candidate)
        {
            var adapter = candidate.Description1;
            if ((((long)adapter.Luid.HighPart << 32) | (uint)adapter.Luid.LowPart) != luid ||
                ((uint)adapter.Flags & 2) != 0) continue;
            var hr = D3D11.D3D11CreateDevice(candidate, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
                new[] { FeatureLevel.Level_11_0, FeatureLevel.Level_10_1 }, out ID3D11Device? device);
            if (hr.Success && device != null) return device;
            device?.Dispose();
            break;
        }
        throw new InvalidOperationException("找不到与代理匹配的硬件显卡");
    }

    private static SafeFileHandle Share(ID3D11Texture2D texture, string name, string? sid, bool readOnly)
    {
        if (!DirectGpuControlBlock.TryCreateSecurityDescriptorForSid(sid, out var sd, out _, readOnly))
            throw new InvalidOperationException("无法建立共享纹理 ACL");
        try { return new SafeFileHandle(RdpD3DRenderer.CreateNamedTextureHandle(texture, name, sd, readOnly), true); }
        finally { DirectGpuControlBlock.FreeSecurityDescriptor(sd); }
    }

    internal FrameTimings? Timings { get; set; }

    private unsafe void Transfer(IDXGIKeyedMutex mutex, ulong from, ulong to, Action action, uint timeout = 250)
    {
        var obj = mutex.NativePointer;
        var table = *(IntPtr**)obj;
        var acquire = (delegate* unmanaged[Stdcall]<IntPtr, ulong, uint, int>)table[8];
        var release = (delegate* unmanaged[Stdcall]<IntPtr, ulong, int>)table[9];
        // Buffered return checks run concurrently with the producer. The timing
        // accumulator is per-producer, so don't mutate it from the reader thread.
        using (new FrameTimings.Span(_buffered ? null : Timings, FrameTimings.Stage.Mutex))
            if (acquire(obj, from, timeout) != 0) throw new InvalidOperationException("显存槽超时或所有者异常退出");
        try
        {
            action();
        }
        finally
        {
            if (release(obj, to) != 0) throw new InvalidOperationException("无法归还显存槽");
            GC.KeepAlive(mutex);
        }
    }

    private int _publishingThread;
    internal void WithInput(Action publish)
    {
        if (!_buffered) throw new InvalidOperationException();
        Transfer(_writer, 1, 0, () =>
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

        internal BufferedPair(DirectFrameSlot owner)
        {
            if (!owner._buffered) throw new InvalidOperationException();
            _owner = owner;
            _bytes = checked(2 * owner.Layout.Budget);
            var total = Interlocked.Add(ref _reserved, _bytes);
            try
            {
                if (total > 256L * 1024 * 1024) throw new InvalidOperationException("显存取帧缓冲区预算已满");
                using var me = WindowsIdentity.GetCurrent();
                for (int i = 0; i < 2; i++)
                {
                    _names[i] = @"Local\YomoriRead_" + Guid.NewGuid().ToString("N");
                    _textures[i] = owner._device.CreateTexture2D(owner._input.Description);
                    _mutexes[i] = _textures[i].QueryInterface<IDXGIKeyedMutex>();
                    _handles[i] = Share(_textures[i], _names[i], me.User?.Value, true);
                }
            }
            catch { Dispose(); throw; }
        }

        internal string Resource(int index) => _names[index];
        internal void Copy(int index, bool reclaim)
        {
            if (_owner._publishingThread != Environment.CurrentManagedThreadId) throw new InvalidOperationException();
            _owner.Transfer(_mutexes[index], reclaim ? 1UL : 0UL, 1, () =>
            {
                _owner._context.CopyResource(_textures[index], _owner._input);
                _owner._context.Flush();
            }, 5);
        }

        internal void Returned(int index) => _owner.Transfer(_mutexes[index], 0, 0, static () => { });

        public void Dispose()
        {
            var bytes = Interlocked.Exchange(ref _bytes, 0);
            if (bytes == 0) return;
            for (int i = 0; i < 2; i++)
            {
                _handles[i]?.Dispose(); _mutexes[i]?.Dispose(); _textures[i]?.Dispose();
            }
            Interlocked.Add(ref _reserved, -bytes);
        }
    }

    internal void CheckReturned()
    {
        // A control-plane acknowledgement alone cannot prove GPU work finished.
        if (_reader != null) Transfer(_reader, 0, 0, static () => { });
    }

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
            Transfer(_reader, 0, 1, () => Transfer(_writer, 1, 0, Copy));
            return string.Empty;
        }
        Transfer(_writer, 1, 0, Copy);
        Vortice.Direct3D11.MappedSubresource mapped;
        using (new FrameTimings.Span(Timings, FrameTimings.Stage.Map))
            mapped = _context.Map(_output, 0, MapMode.Read, MapFlags.None);
        try
        {
            int stride = checked((int)mapped.RowPitch), rowBytes = _width * 4;
            if (mapped.DataPointer == IntPtr.Zero || stride < rowBytes) throw new InvalidOperationException("无效的显存行距");
            if (_pixels != IntPtr.Zero)
            {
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
            using var image = new Bitmap(_width, _height, stride, PixelFormat.Format32bppRgb, mapped.DataPointer);
            var (width, height) = Layout.Scaled(maxWidth);
            using var scaled = width == _width ? null : new Bitmap(image, width, height);
            using var png = new MemoryStream();
            (scaled ?? image).Save(png, ImageFormat.Png);
            if (png.Length > (AgentProtocol.MaxShotLineBytes - 1024) / 4 * 3)
                throw new InvalidOperationException("PNG 超过协议上限，请缩小截取区域");
            return Convert.ToBase64String(png.GetBuffer(), 0, checked((int)png.Length));
        }
        finally { _context.Unmap(_output, 0); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_pixels != IntPtr.Zero) UnmapViewOfFile(_pixels);
        _outputHandle?.Dispose(); _inputHandle?.Dispose();
        _reader?.Dispose(); _writer?.Dispose();
        if (!_buffered) _output?.Dispose();
        _input?.Dispose(); _context?.Dispose(); _device?.Dispose();
        Interlocked.Add(ref _reserved, -Layout.Budget);
    }

    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileMappingW(IntPtr file, ref RdpD3DRenderer.Win32SecurityAttributes security,
        uint protect, uint high, uint low, string name);
    [DllImport("kernel32", SetLastError = true)]
    private static extern IntPtr MapViewOfFile(SafeFileHandle handle, uint access, uint high, uint low, nuint bytes);
    [DllImport("kernel32")]
    private static extern bool UnmapViewOfFile(IntPtr address);
}
