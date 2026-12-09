using System.Net;

namespace Skjold.Dns.Filtering;

public static class DomainValidator
{
    private static readonly HashSet<string> IgnoredHostNames = new(StringComparer.Ordinal)
    {
        "localhost", "localhost.localdomain", "local", "broadcasthost", "localhost4", "localhost6",
        "ip6-localhost", "ip6-loopback", "ip6-localnet", "ip6-mcastprefix", "ip6-allnodes",
        "ip6-allrouters", "ip6-allhosts", "0.0.0.0",
    };

    /// <summary>
    /// Normalizes a domain (lowercase, no trailing dot) and checks that it's a plausible host name.
    /// Underscores are allowed since lists contain names like _dmarc or service labels.
    /// Returns null when the value isn't a usable domain.
    /// </summary>
    public static string? Normalize(ReadOnlySpan<char> value)
    {
        value = value.Trim();
        if (value.EndsWith('.'))
            value = value[..^1];
        if (value.IsEmpty || value.Length > 253)
            return null;

        // Each label needs at least one letter or digit; real-world lists contain odd but
        // resolvable names (leading hyphens, underscores), so we don't enforce strict hostname rules.
        var labelLength = 0;
        var labelHasAlphanumeric = false;
        foreach (var c in value)
        {
            if (c == '.')
            {
                if (!labelHasAlphanumeric)
                    return null;
                labelLength = 0;
                labelHasAlphanumeric = false;
                continue;
            }

            if (char.IsAsciiLetterOrDigit(c))
                labelHasAlphanumeric = true;
            else if (c != '-' && c != '_')
                return null;
            if (++labelLength > 63)
                return null;
        }

        if (!labelHasAlphanumeric)
            return null;

        var normalized = value.ToString().ToLowerInvariant();
        if (IgnoredHostNames.Contains(normalized) || IPAddress.TryParse(normalized, out _))
            return null;
        return normalized;
    }
}
