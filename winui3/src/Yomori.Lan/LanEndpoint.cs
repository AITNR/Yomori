using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using QRCoder;

namespace Yomori.Lan;

public sealed record LanEndpointOptions(Guid Workspace, Guid Epoch, string AdapterId, Guid NetworkId,
    string Address, int PrefixLength, int Port, string CertificateSha256);

public sealed class LanEndpoint : IDisposable
{
    private readonly LanEndpointOptions _options;
    public IPAddress Address { get; }
    public X509Certificate2 Certificate { get; }
    public string Origin => new UriBuilder(Uri.UriSchemeHttps, Address.ToString(), _options.Port).Uri.GetLeftPart(UriPartial.Authority);

    internal LanEndpoint(LanEndpointOptions options, IPAddress address, X509Certificate2 certificate) =>
        (_options, Address, Certificate) = (options, address, certificate);

    public static LanEndpoint ResolveEndpoint(LanEndpointOptions options)
    {
        var ip = Validate(options, LanNetworks.Discover());
        var certificate = LanCertificates.Open(options.CertificateSha256, ip);
        return new(options, ip, certificate);
    }

    internal static IPAddress Validate(LanEndpointOptions options, LanNetwork[] current)
    {
        if (options.Workspace == Guid.Empty || options.Epoch == Guid.Empty || options.NetworkId == Guid.Empty ||
            !Guid.TryParse(options.AdapterId, out var adapter) || adapter == Guid.Empty || options.Port is < 1 or > 65535 ||
            !IPAddress.TryParse(options.Address, out var ip) || options.Address != ip.ToString() || !Usable(ip, options.PrefixLength) ||
            !current.Any(n => n.AdapterId == options.AdapterId && n.NetworkId == options.NetworkId &&
                n.Address == options.Address && n.PrefixLength == options.PrefixLength))
            throw new InvalidOperationException("选定的专用网络、工作区或地址无效，请刷新后重新选择。");
        return ip;
    }

    public bool IsCurrent()
    {
        try
        {
            Validate(_options, LanNetworks.Discover());
            return LanCertificates.Matches(Certificate, Address, DateTimeOffset.UtcNow);
        }
        catch (Exception) { return false; } // No profile or unreadable metadata must close the listener.
    }

    public bool Allows(IPAddress? local, IPAddress? remote) =>
        Allows(Address, _options.PrefixLength, local, remote);

    internal static bool Allows(IPAddress address, int prefix, IPAddress? local, IPAddress? remote) =>
        address.Equals(local) && remote != null && !remote.IsIPv4MappedToIPv6 && Usable(address, prefix) &&
        Usable(remote, prefix) && ((Number(address) ^ Number(remote)) & Mask(prefix)) == 0;

    private static uint Number(IPAddress value) => BinaryPrimitives.ReadUInt32BigEndian(value.GetAddressBytes());
    private static uint Mask(int prefix) => uint.MaxValue << (32 - prefix);

    internal static bool Usable(IPAddress value, int prefix)
    {
        if (value.AddressFamily != AddressFamily.InterNetwork || prefix is < 8 or > 30) return false;
        var ip = Number(value);
        uint host = ip & ~Mask(prefix);
        if (host == 0 || host == ~Mask(prefix)) return false;
        return (ip & 0xff000000) == 0x0a000000 || (prefix >= 12 && (ip & 0xfff00000) == 0xac100000) ||
            (prefix >= 16 && (ip & 0xffff0000) == 0xc0a80000);
    }

    public byte[] AddressQrPng() => PngByteQRCodeHelper.GetQRCode(Origin, QRCodeGenerator.ECCLevel.M, 8);
    public void Dispose() => Certificate.Dispose();
}
