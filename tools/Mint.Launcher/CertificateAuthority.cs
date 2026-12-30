using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Mint.Launcher;

/// <summary>
/// Private CA kept next to the launcher (never installed in the Windows store). Issues per-host
/// certificates for the TLS interception of the server-list request.
/// </summary>
public sealed class CertificateAuthority
{
    readonly X509Certificate2 _ca;
    readonly ConcurrentDictionary<string, X509Certificate2> _leaves = new(StringComparer.OrdinalIgnoreCase);

    public CertificateAuthority(string pfxPath)
    {
        if (File.Exists(pfxPath))
        {
            _ca = new X509Certificate2(pfxPath, (string?)null, X509KeyStorageFlags.Exportable);
            return;
        }
        using var key = RSA.Create(2048);
        var req = new CertificateRequest("CN=Mint Local CA", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        using var ca = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        Directory.CreateDirectory(Path.GetDirectoryName(pfxPath)!);
        File.WriteAllBytes(pfxPath, ca.Export(X509ContentType.Pfx));
        _ca = new X509Certificate2(pfxPath, (string?)null, X509KeyStorageFlags.Exportable);
    }

    public X509Certificate2 For(string host) => _leaves.GetOrAdd(host, Issue);

    X509Certificate2 Issue(string host)
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest($"CN={host}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(host);
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        var serial = RandomNumberGenerator.GetBytes(12);
        using var cert = req.Create(_ca, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2), serial);
        using var withKey = cert.CopyWithPrivateKey(key);
        // SslStream on Windows needs a persisted/exportable key: round-trip through PFX.
        return new X509Certificate2(withKey.Export(X509ContentType.Pfx), (string?)null, X509KeyStorageFlags.Exportable);
    }
}
