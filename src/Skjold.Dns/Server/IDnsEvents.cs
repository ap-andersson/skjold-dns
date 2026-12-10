using Skjold.Dns.Upstream;

namespace Skjold.Dns.Server;

/// <summary>
/// Things the DNS side notices that people should hear about (the server turns them into event log entries).
/// Called from the query path: implementations must be quick and must not throw.
/// </summary>
public interface IDnsEvents
{
    /// <summary>An upstream failed again and again (<paramref name="failuresInARow"/>) and is being skipped.</summary>
    void UpstreamDown(UpstreamServer server, string reason, int failuresInARow);

    /// <summary>An upstream answered again after being skipped.</summary>
    void UpstreamBack(UpstreamServer server);

    /// <summary>A device is being refused for asking too much (reported at most about once a minute per device).</summary>
    void ClientRateLimited(string client, string reason);

    /// <summary>The listener had no room for a query (too many in flight) and dropped or refused it.</summary>
    void ListenerFull();
}

/// <summary>Nobody listening.</summary>
public sealed class NoDnsEvents : IDnsEvents
{
    public static readonly NoDnsEvents Instance = new();

    public void UpstreamDown(UpstreamServer server, string reason, int failuresInARow) { }
    public void UpstreamBack(UpstreamServer server) { }
    public void ClientRateLimited(string client, string reason) { }
    public void ListenerFull() { }
}
