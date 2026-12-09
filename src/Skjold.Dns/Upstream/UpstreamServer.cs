using System.Diagnostics.CodeAnalysis;
using System.Net;

namespace Skjold.Dns.Upstream;

/// <summary>A plain DNS upstream (UDP with TCP fallback).</summary>
public sealed record UpstreamServer(IPEndPoint EndPoint)
{
    public const int DefaultPort = 53;

    public override string ToString() => EndPoint.Port == DefaultPort ? EndPoint.Address.ToString() : EndPoint.ToString();

    /// <summary>Parses "1.1.1.1", "1.1.1.1:5353", "2606:4700::1111" or "[2606:4700::1111]:53".</summary>
    public static bool TryParse(string? value, [NotNullWhen(true)] out UpstreamServer? server)
    {
        server = null;
        if (string.IsNullOrWhiteSpace(value))
            return false;
        value = value.Trim();

        if (IPAddress.TryParse(value, out var address))
        {
            server = new UpstreamServer(new IPEndPoint(address, DefaultPort));
            return true;
        }

        if (IPEndPoint.TryParse(value, out var endPoint) && endPoint.Port != 0)
        {
            server = new UpstreamServer(endPoint);
            return true;
        }

        return false;
    }

    public static UpstreamServer Parse(string value) =>
        TryParse(value, out var server) ? server : throw new FormatException($"Invalid upstream '{value}'");
}
