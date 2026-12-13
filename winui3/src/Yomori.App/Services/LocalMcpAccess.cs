using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Yomori.Services;

internal sealed class LocalMcpAccess
{
    private readonly byte[] _token;
    internal LocalMcpAccess(string? token) => _token = Encoding.UTF8.GetBytes(token?.Trim() ?? "");
    internal bool TokenRequired => _token.Length != 0;
    internal string FrameAccess => TokenRequired ? "bearer" : "loopback";

    private static bool Loopback(IPAddress address) =>
        IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);

    internal static bool Accept(IPEndPoint? local, IPEndPoint? remote, int port, string? host, string? origin)
    {
        if (origin != null || local == null || remote == null || local.Port != port ||
            !Loopback(local.Address) || !Loopback(remote.Address) || host == null) return false;
        int colon = host.LastIndexOf(':');
        if (colon < 1 || !int.TryParse(host.AsSpan(colon + 1), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out int requested) || requested != port) return false;
        var name = host.AsSpan(0, colon);
        return name.Equals("localhost", StringComparison.OrdinalIgnoreCase) || name.SequenceEqual("127.0.0.1") || name.SequenceEqual("[::1]");
    }

    // Frames accept Bearer only. Legacy control may also supply the original header/query argument.
    internal bool Authorized(string? authorization, string? legacyControlToken = null)
    {
        if (!TokenRequired) return true;
        var auth = authorization?.Trim() ?? "";
        var value = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? auth[7..].Trim() : legacyControlToken?.Trim();
        return !string.IsNullOrEmpty(value) && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(value), _token);
    }

    internal static bool CanOpen(bool window, bool control, bool allowControl) => !control || (window && allowControl);
}
