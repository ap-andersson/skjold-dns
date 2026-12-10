namespace Skjold.Dns.Server;

/// <summary>
/// Names that devices ask to find out whether the network wants them to use its DNS. Answering "doesn't exist"
/// keeps them on SkjoldDNS, so blocking works for them too. Pi-hole does the same by default.
/// </summary>
public static class SpecialNames
{
    /// <summary>The query log's source id for each check (with FilterSource.BuiltIn).</summary>
    public const long FirefoxDoh = 1, PrivateRelay = 2;

    /// <summary>
    /// Firefox asks before turning on its own DNS over HTTPS by default; "doesn't exist" means "don't".
    /// https://support.mozilla.org/kb/canary-domain-use-application-dnsnet
    /// </summary>
    public const string FirefoxCanary = "use-application-dns.net";

    /// <summary>
    /// Apple devices ask these before sending traffic through iCloud Private Relay, which would also take their DNS
    /// past the network. "Doesn't exist" turns it off on this network (the device tells its user so).
    /// https://developer.apple.com/support/prepare-your-network-for-icloud-private-relay
    /// </summary>
    public static readonly string[] PrivateRelayNames = ["mask.icloud.com", "mask-h2.icloud.com"];

    /// <summary>Which check <paramref name="name"/> is, if it's one that's turned on; null otherwise.</summary>
    /// <param name="name">Lowercase, without the trailing dot.</param>
    public static long? Match(string name, DnsSettings settings)
    {
        if (settings.StopFirefoxDoh && name == FirefoxCanary)
            return FirefoxDoh;
        if (settings.StopPrivateRelay && PrivateRelayNames.Contains(name))
            return PrivateRelay;
        return null;
    }
}
