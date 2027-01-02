using System.Runtime.InteropServices;

// No HWND, capture API, shared resource, device switch or desktop input. Textures are
// initialized from constant BGRA pixels on a private D3D11 video device.
internal sealed class SyntheticD3D11 : IDisposable
{
    private const int Unsupported = unchecked((int)0x887A0004);
    private const int NotFound = unchecked((int)0x887A0002);
    private nint _device;
    private readonly List<nint> _textures = [];

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct AdapterDescription
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Name;
        public uint Vendor, Device, Subsystem, Revision;
        public nuint VideoMemory, SystemMemory, SharedMemory;
        public uint LuidLow, LuidHigh, Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Description
    {
        public uint Width, Height, Mips, ArraySize, Format, Count, Quality, Usage, Bind, Cpu, Misc;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InitialData
    {
        public nint Data;
        public uint Pitch, SlicePitch;
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int CreateDXGIFactory1(in Guid iid, out nint factory);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int D3D11CreateDevice(nint adapter, uint driver, nint software, uint flags,
        uint[] levels, int levelCount, int sdk, out nint device, nint selected, nint context);

    private delegate int EnumAdapters(nint factory, int index, out nint adapter);
    private delegate int GetDesc1(nint adapter, out AdapterDescription description);
    private delegate int CreateTexture2D(nint device, in Description desc, in InitialData data, out nint texture);

    private static T Slot<T>(nint instance, int index) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), index * nint.Size));

    private SyntheticD3D11(nint device) => _device = device;

    internal static SyntheticD3D11? Open(int index)
    {
        Guid iid = new("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
        Marshal.ThrowExceptionForHR(CreateDXGIFactory1(iid, out var factory));
        try
        {
            var hr = Slot<EnumAdapters>(factory, 12)(factory, index, out var adapter);
            if (hr == NotFound) return null;
            Marshal.ThrowExceptionForHR(hr);
            try
            {
                Marshal.ThrowExceptionForHR(Slot<GetDesc1>(adapter, 10)(adapter, out var description));
                if ((description.Flags & 2) != 0) throw new NotSupportedException("Software adapter.");
                hr = D3D11CreateDevice(adapter, 0, 0, 0x820, [0xb000, 0xa100], 2, 7, out var device, 0, 0);
                if (hr == Unsupported) throw new NotSupportedException("No D3D11 video support.");
                Marshal.ThrowExceptionForHR(hr);
                return new(device);
            }
            finally { Marshal.Release(adapter); }
        }
        finally { Marshal.Release(factory); }
    }

    internal nint Texture(int width, int height, byte gray, uint format = 87, uint misc = 0)
    {
        var desc = new Description { Width = (uint)width, Height = (uint)height, Mips = 1, ArraySize = 1,
            Format = format, Count = 1, Bind = 8, Misc = misc };
        var pixels = GC.AllocateUninitializedArray<uint>(checked(width * height), pinned: true);
        Array.Fill(pixels, 0xff000000u | (uint)gray * 0x10101u);
        var initial = new InitialData { Data = Marshal.UnsafeAddrOfPinnedArrayElement(pixels, 0),
            Pitch = (uint)(width * 4), SlicePitch = (uint)(width * height * 4) };
        var hr = Slot<CreateTexture2D>(_device, 5)(_device, desc, initial, out var texture);
        GC.KeepAlive(pixels);
        Marshal.ThrowExceptionForHR(hr);
        _textures.Add(texture);
        return texture;
    }

    public void Dispose()
    {
        foreach (var texture in _textures) Marshal.Release(texture);
        _textures.Clear();
        if (_device != 0) Marshal.Release(_device);
        _device = 0;
    }
}
