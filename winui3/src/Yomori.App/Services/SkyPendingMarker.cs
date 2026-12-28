using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Yomori.Services;

// Same 96-byte format as earlier builds; no names, input or reusable authority.
internal static class SkyPendingMarker
{
    internal static string Create(int session)
    {
        if (session <= 0) throw new ArgumentOutOfRangeException(nameof(session));
        string nonce = Guid.NewGuid().ToString("N");
        return nonce + Tag(nonce, (uint)session);
    }
    private static string Tag(string nonce, uint session) => Convert.ToHexString(SHA256.HashData(
        Encoding.ASCII.GetBytes(nonce + ":" + session.ToString(System.Globalization.CultureInfo.InvariantCulture))));
    internal static bool Valid(string data) => data.Length == 96 && data.All(char.IsAsciiHexDigit) &&
        data[32..] == data[32..].ToUpperInvariant();
    internal static bool Matches(string data, uint session) => Valid(data) && Tag(data[..32], session) == data[32..];
    internal static bool CanRecover(string data, bool complete, IReadOnlyList<uint> sessions) =>
        complete && sessions.Count > 0 && Valid(data) && !sessions.Any(id => Matches(data, id));

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint disposition, uint attributes, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref byte data, uint size);

    // Compare and retire the same object with exclusive read + DELETE access. Never
    // unlink by path after a delayed session query: that path may now be a new run.
    internal static bool Retire(string path, string expected) => Retire(path, expected, out _);
    internal static bool Retire(string path, string expected, out int stage)
    {
        stage = 1;
        if (!Valid(expected)) return false;
        stage = 2;
        using var handle = CreateFileW(path, 0x80010000, 0, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid) return false;
        stage = 3;
        if (RandomAccess.GetLength(handle) != 96) return false;
        stage = 4;
        Span<byte> bytes = stackalloc byte[96];
        if (RandomAccess.Read(handle, bytes, 0) != bytes.Length) return false;
        stage = 5;
        if (!bytes.SequenceEqual(Encoding.ASCII.GetBytes(expected))) return false;
        stage = 6;
        byte delete = 1;
        if (!SetFileInformationByHandle(handle, 4, ref delete, 1)) return false; // FileDispositionInfo
        stage = 0;
        return true;
    }
}
