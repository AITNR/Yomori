using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Yomori.Lan;

public sealed record LanCertificate(string Sha256, DateTime Expires, string? RootPath, string? RootSha256)
{
    public override string ToString() => $"{(RootPath == null ? "系统信任" : "本地签发")} · 有效至 {Expires:d} · {Sha256[..12]}…";
}

public static class LanCertificates
{
    private const string ServerAuth = "1.3.6.1.5.5.7.3.1";
    private static string Hash(X509Certificate2 cert) => cert.GetCertHashString(HashAlgorithmName.SHA256);
    private static string RootPath(string hash) => Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "Yomori", "Web", "Certificates", hash + ".cer");

    public static LanCertificate[] Find(IPAddress ip)
    {
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        var result = new List<LanCertificate>();
        foreach (var certificate in store.Certificates)
        {
            using (certificate)
            {
                try
                {
                    if (Matches(certificate, ip, DateTimeOffset.UtcNow) && Inspect(certificate) is { } item) result.Add(item);
                }
                catch (CryptographicException) { } // Malformed or inaccessible certificates are not candidates.
            }
        }
        return result.OrderBy(c => c.RootPath != null).ThenByDescending(c => c.Expires).ToArray();
    }

    internal static X509Certificate2 Open(string hash, IPAddress ip)
    {
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        X509Certificate2? selected = null;
        foreach (var certificate in store.Certificates)
        {
            if (Hash(certificate) == hash && selected == null) selected = certificate;
            else certificate.Dispose();
        }
        if (selected != null)
        {
            try
            {
                if (Matches(selected, ip, DateTimeOffset.UtcNow) && Inspect(selected) != null) return selected;
            }
            catch { selected.Dispose(); throw; }
            selected.Dispose();
        }
        throw new InvalidOperationException("未找到地址匹配、有效且有私钥的 HTTPS 证书，请重新配置。");
    }

    internal static bool Matches(X509Certificate2 cert, IPAddress ip, DateTimeOffset now) =>
        cert.HasPrivateKey && now >= cert.NotBefore && now < cert.NotAfter &&
        cert.MatchesHostname(ip.ToString(), allowWildcards: false, allowCommonName: false) &&
        !cert.Extensions.OfType<X509BasicConstraintsExtension>().Any(c => c.CertificateAuthority) &&
        cert.Extensions.OfType<X509EnhancedKeyUsageExtension>().All(e => e.EnhancedKeyUsages.Cast<Oid>().Any(o => o.Value == ServerAuth)) &&
        cert.Extensions.OfType<X509KeyUsageExtension>().All(e => e.KeyUsages.HasFlag(X509KeyUsageFlags.DigitalSignature));

    private static LanCertificate? Inspect(X509Certificate2 certificate)
    {
        var hash = Hash(certificate);
        var path = RootPath(hash);
        using var root = File.Exists(path) ? new X509Certificate2(File.ReadAllBytes(path)) : null;
        using var chain = new X509Chain();
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.ApplicationPolicy.Add(new(ServerAuth));
        chain.ChainPolicy.RevocationMode = X509RevocationMode.Offline;
        if (root != null)
        {
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(root);
            // Our single-use offline issuer has no revocation distribution point.
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        }
        if (!chain.Build(certificate)) return null;
        return new(hash, certificate.NotAfter, root == null ? null : path, root == null ? null : Hash(root));
    }

    // Explicit desktop action only. The signing key is ephemeral. Store only a non-exportable
    // server key in this user's personal store and the public issuer on disk, never in Trusted Roots.
    public static LanCertificate CreateLocal(IPAddress address, int prefixLength)
    {
        if (!LanEndpoint.Usable(address, prefixLength))
            throw new InvalidOperationException("请选择专用局域网 IPv4 地址。");
        using var key = CngKey.Create(CngAlgorithm.ECDsaP256, "Yomori.Web." + Guid.NewGuid().ToString("N"), new()
        {
            ExportPolicy = CngExportPolicies.None,
            KeyUsage = CngKeyUsages.Signing
        });
        try
        {
            using var serverKey = new ECDsaCng(key);
            using var certificate = Issue(address, serverKey, out var publicRoot);
            var path = RootPath(Hash(certificate));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) file.Write(publicRoot);
            try
            {
                var item = Inspect(certificate) ?? throw new CryptographicException("本地证书链验证失败。");
                using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
                store.Open(OpenFlags.ReadWrite);
                store.Add(certificate);
                return item;
            }
            catch { File.Delete(path); throw; }
        }
        catch { key.Delete(); throw; }
    }

    internal static X509Certificate2 Issue(IPAddress address, ECDsa serverKey, out byte[] publicRoot)
    {
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var now = DateTimeOffset.UtcNow;
        var issuer = new CertificateRequest($"CN=Yomori LAN {Guid.NewGuid():N}", signingKey, HashAlgorithmName.SHA256);
        issuer.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        issuer.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        issuer.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(issuer.PublicKey, false));
        using var root = issuer.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(366));
        publicRoot = root.Export(X509ContentType.Cert);
        var request = new CertificateRequest($"CN={address}", serverKey, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(address);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid(ServerAuth) }, false));
        using var leaf = request.Create(root, now.AddMinutes(-5), now.AddDays(365), RandomNumberGenerator.GetBytes(16));
        return leaf.CopyWithPrivateKey(serverKey);
    }
}
