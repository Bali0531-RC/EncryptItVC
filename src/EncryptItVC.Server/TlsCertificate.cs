using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace EncryptItVC.Server;

public static class TlsCertificate
{
    /// <summary>Loads the configured PFX, or creates/loads a persistent self-signed certificate.</summary>
    public static X509Certificate2 LoadOrCreate(ServerConfig cfg)
    {
        if (!string.IsNullOrWhiteSpace(cfg.Security.Tls_Cert_Path))
        {
            var p = cfg.Resolve(cfg.Security.Tls_Cert_Path);
            Log.Info($"Using TLS certificate {p}");
            return X509CertificateLoader.LoadPkcs12FromFile(p, cfg.Security.Tls_Cert_Password);
        }

        var path = cfg.Resolve("data/server.pfx");
        if (File.Exists(path))
        {
            try
            {
                var existing = X509CertificateLoader.LoadPkcs12FromFile(path, "");
                if (existing.NotAfter > DateTime.Now.AddDays(30)) return existing;
                Log.Warn("Self-signed certificate is about to expire; generating a new one (clients will be asked to re-trust it)");
            }
            catch (Exception ex) { Log.Warn($"Could not read {path}: {ex.Message}; generating a new certificate"); }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var name = Dns.GetHostName();
        var req = new CertificateRequest($"CN={cfg.Server.Name} ({name})", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddDnsName(name);
        san.AddIpAddress(IPAddress.Loopback);
        san.AddIpAddress(IPAddress.IPv6Loopback);
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        File.WriteAllBytes(path, cert.Export(X509ContentType.Pfx, ""));
        try { if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
        Log.Info($"Generated self-signed TLS certificate {path}");
        return X509CertificateLoader.LoadPkcs12FromFile(path, "");
    }

    public static string Fingerprint(X509Certificate2 cert) => Convert.ToHexString(cert.GetCertHash(HashAlgorithmName.SHA256));
}
