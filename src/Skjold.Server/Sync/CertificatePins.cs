using System.Collections.Concurrent;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Skjold.Server.Services;

namespace Skjold.Server.Sync;

/// <summary>
/// Which HTTPS certificates this instance accepts when it talks to the others of its group: only the ones in the
/// member list (each instance's fingerprint is copied to all of them), plus one the user confirmed while joining.
/// Self-signed certificates can't be checked the usual way, so this replaces it: a stranger's certificate is refused
/// even if a browser would trust it.
/// </summary>
public sealed class CertificatePins
{
    private readonly Func<IEnumerable<string?>> _members;
    private readonly ConcurrentDictionary<string, int> _expected = new();

    public CertificatePins(MemberStore members) : this(() => members.All.Select(m => m.Fingerprint))
    {
    }

    /// <param name="members">The fingerprints of the group's instances, read on every new connection.</param>
    public CertificatePins(Func<IEnumerable<string?>> members) => _members = members;

    public bool Accepts(X509Certificate? certificate)
    {
        if (certificate is null)
            return false;
        var fingerprint = ServerCertificate.FingerprintOf(certificate);
        return _expected.TryGetValue(fingerprint, out var count) && count > 0 || _members().Contains(fingerprint);
    }

    /// <summary>Accepts <paramref name="fingerprint"/> too until the result is disposed (while joining).</summary>
    public IDisposable Expect(string fingerprint)
    {
        _expected.AddOrUpdate(fingerprint, 1, (_, n) => n + 1);
        return new Release(() => _expected.AddOrUpdate(fingerprint, 0, (_, n) => n - 1));
    }

    /// <summary>True when a request failed because the other side's certificate isn't one of the pinned ones.</summary>
    public static bool IsRefusedCertificate(Exception ex) =>
        ex is HttpRequestException { InnerException: System.Security.Authentication.AuthenticationException };

    /// <summary>What to tell people when a request to another instance failed.</summary>
    public static string Describe(Exception ex) => IsRefusedCertificate(ex)
        ? "Its certificate isn't the one the group knows, so this instance won't talk to it. If it was reinstalled, remove it from the group and join again."
        : ex.Message;

    /// <summary>The handler for requests to other instances: HTTPS only to pinned certificates.</summary>
    public SocketsHttpHandler CreateHandler() => new()
    {
        SslOptions = new SslClientAuthenticationOptions
        {
            RemoteCertificateValidationCallback = (_, certificate, _, _) => Accepts(certificate),
        },
        // Pooled connections were checked once; recheck now and then so a removed instance's certificate stops working.
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
    };

    /// <summary>
    /// Connects to <paramref name="url"/> and returns its certificate's fingerprint without trusting it, for the
    /// user to compare with the one the primary shows. Null for http:// addresses (no certificate).
    /// </summary>
    public static async Task<string?> FetchFingerprintAsync(Uri url, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (url.Scheme != Uri.UriSchemeHttps)
            return null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(url.Host.Trim('[', ']'), url.Port, cts.Token);
        string? fingerprint = null;
        await using var tls = new SslStream(tcp.GetStream(), false, (_, certificate, _, _) =>
        {
            if (certificate is not null)
                fingerprint = ServerCertificate.FingerprintOf(certificate);
            return true; // only looking: nothing is sent over this connection
        });
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = url.IdnHost }, cts.Token);
        return fingerprint;
    }

    private sealed class Release(Action release) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
                release();
        }
    }
}
