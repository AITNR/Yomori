using System.Runtime.InteropServices;
using Vortice.Direct3D11;

namespace Yomori.Services;

internal static class SharedTextureHandle
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Win32SecurityAttributes
    {
        public uint nLength;
        public IntPtr lpSecurityDescriptor;
        public int bInheritHandle;
    }

    private const uint DxgiSharedResourceReadWrite = 0x80000001u;
    internal static unsafe IntPtr CreateNamedTextureHandle(ID3D11Texture2D texture, string name, IntPtr descriptor, bool readOnly = false)
    {
        var iid = new Guid("30961379-4609-4a41-998e-54fe567ee0c1");
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(texture.NativePointer, ref iid, out var resource));
        try
        {
            var createHandle = (delegate* unmanaged[Stdcall]<IntPtr, Win32SecurityAttributes*, uint, char*, IntPtr*, int>)(*(IntPtr**)resource)[13];
            var security = new Win32SecurityAttributes
            {
                nLength = (uint)sizeof(Win32SecurityAttributes),
                lpSecurityDescriptor = descriptor,
            };
            IntPtr handle = IntPtr.Zero;
            fixed (char* namePtr = name)
            {
                const uint dxgiSharedResourceRead = 0x80000000u;
                Marshal.ThrowExceptionForHR(createHandle(resource, &security, readOnly ? dxgiSharedResourceRead : DxgiSharedResourceReadWrite, namePtr, &handle));
            }
            if (handle == IntPtr.Zero) throw new InvalidOperationException("CreateSharedHandle returned a null handle");
            return handle;
        }
        finally { Marshal.Release(resource); }
    }
}
