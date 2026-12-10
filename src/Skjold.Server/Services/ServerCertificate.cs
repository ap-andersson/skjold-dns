using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Skjold.Server.Services;

/// <summary>
/// This instance's own HTTPS certificate: self-signed, made on first start and kept in the data dir, so its
/// fingerprint stays the same across restarts and updates. Browsers warn about it once; other instances of the
/// group pin it by fingerprint instead (see <see cref="CertificatePins"/>).
/// </summary>
public sealed class ServerCertificate
{
    public const string FileName = "https.pfx";
    /// <summary>Long, because a new certificate means a new fingerprint, and the other instances would refuse it.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(20 * 365);

    public ServerCertificate(string dataDir, ILogger<ServerCertificate>? logger = null)
    {
        var path = Path.Combine(dataDir, FileName);
        if (File.Exists(path))
            Certificate = X509CertificateLoader.LoadPkcs12FromFile(path, null);
        else
        {
            Directory.CreateDirectory(dataDir);
            var pfx = Create();
            File.WriteAllBytes(path, pfx);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Certificate = X509CertificateLoader.LoadPkcs12(pfx, null);
            logger?.LogInformation("Made a new HTTPS certificate, fingerprint {Fingerprint}", FingerprintOf(Certificate));
        }

        Fingerprint = FingerprintOf(Certificate);
    }

    public X509Certificate2 Certificate { get; }

    /// <summary>SHA-256 of the certificate, as browsers show it: AB:CD:…</summary>
    public string Fingerprint { get; }

    public static string FingerprintOf(X509Certificate certificate) =>
        Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData())).Chunk(2).Select(c => new string(c)).Aggregate((a, b) => a + ":" + b);

    /// <summary>Compares fingerprints however they were written (case, colons, spaces).</summary>
    public static string? Normalize(string? fingerprint)
    {
        if (string.IsNullOrWhiteSpace(fingerprint))
            return null;
        var hex = new string(fingerprint.Where(Uri.IsHexDigit).Select(char.ToUpperInvariant).ToArray());
        return hex.Length == 64 ? string.Join(":", hex.Chunk(2).Select(c => new string(c))) : null;
    }

    /// <summary>A self-signed ECDSA certificate for this machine's names and addresses, as PKCS#12 bytes.</summary>
    private static byte[] Create()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var name = Environment.MachineName;
        var request = new CertificateRequest($"CN=SkjoldDNS {name}", key, HashAlgorithmName.SHA256);

        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        if (Uri.CheckHostName(name) == UriHostNameType.Dns && name != "localhost")
            names.AddDnsName(name.ToLowerInvariant());
        names.AddIpAddress(IPAddress.Loopback);
        names.AddIpAddress(IPAddress.IPv6Loopback);
        foreach (var address in OwnAddresses())
            names.AddIpAddress(address);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false)); // server auth

        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddDays(-1), now + Lifetime);
        return certificate.Export(X509ContentType.Pkcs12);
    }

    private static IEnumerable<IPAddress> OwnAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses.Select(u => u.Address))
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork || (a.AddressFamily == AddressFamily.InterNetworkV6 && !a.IsIPv6LinkLocal))
                .Distinct()
                .ToList();
        }
        catch (NetworkInformationException)
        {
            return [];
        }
    }
}
