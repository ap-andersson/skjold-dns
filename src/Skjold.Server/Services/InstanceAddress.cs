using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace Skjold.Server.Services;

/// <summary>
/// The addresses instances use for each other. With HTTPS on (as in the container image), they are
/// https://IP:port: IPs rather than names, since names may only resolve on some machines.
/// </summary>
public sealed class InstanceAddress(IServer server, ILogger<InstanceAddress> logger)
{
    /// <summary>The port this instance serves HTTPS on, or null when it serves only HTTP (development).</summary>
    public int? HttpsPort =>
        server.Features.Get<IServerAddressesFeature>()?.Addresses
            .Select(a => Uri.TryCreate(a.Replace("://+", "://0.0.0.0").Replace("://*", "://0.0.0.0"), UriKind.Absolute, out var uri) ? uri : null)
            .FirstOrDefault(u => u?.Scheme == Uri.UriSchemeHttps)?.Port;

    /// <summary>
    /// An address someone typed: "192.168.1.2", "192.168.1.2:9443" or a full URL. Without a scheme it is https when this
    /// instance serves HTTPS (on this instance's HTTPS port if none is given), http otherwise. Null when unusable.
    /// </summary>
    public string? Normalize(string? input)
    {
        var value = input?.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(value))
            return null;
        if (!value.Contains("://", StringComparison.Ordinal))
            value = HttpsPort is { } port
                ? Uri.TryCreate("https://" + value, UriKind.Absolute, out var bare) && bare.IsDefaultPort && !value.EndsWith(":443", StringComparison.Ordinal)
                    ? $"https://{value}:{port}"
                    : "https://" + value
                : "http://" + value;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.Host.Length > 0
               && string.IsNullOrEmpty(uri.Query)
            ? value
            : null;
    }

    /// <summary>
    /// How the other instances should reach this one, from the address the browser used. With HTTPS on: its HTTPS port,
    /// and a name the browser used is swapped for its IP address. Otherwise the browser's address as it is.
    /// </summary>
    public async Task<string?> OwnAsync(string? browserAddress, HttpContext http, CancellationToken cancellationToken)
    {
        var normalized = Normalize(browserAddress);
        if (normalized is null || HttpsPort is not { } port)
            return normalized;
        var uri = new Uri(normalized);
        var host = uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6 ? uri.Host : await AddressOfAsync(uri.DnsSafeHost, http, cancellationToken);
        return $"https://{host}:{port}";
    }

    private async Task<string> AddressOfAsync(string name, HttpContext http, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            var addresses = (await System.Net.Dns.GetHostAddressesAsync(name, timeout.Token)).Where(a => !IPAddress.IsLoopback(a)).ToList();
            var found = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses.FirstOrDefault();
            if (found is not null)
                return Format(found);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug("Couldn't look up {Name}: {Message}", name, ex.Message);
        }

        // The address the browser reached; right with host networking, a container address with Docker's bridge.
        var local = http.Connection.LocalIpAddress;
        return local is not null && !IPAddress.IsLoopback(local) ? Format(local.IsIPv4MappedToIPv6 ? local.MapToIPv4() : local) : name;
    }

    private static string Format(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{address}]" : address.ToString();
}
