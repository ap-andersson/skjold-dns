using Skjold.Dns.Filtering;

namespace Skjold.Dns.Server;

public enum QueryStatus
{
    /// <summary>Forwarded upstream; no rule matched.</summary>
    Forwarded = 0,
    /// <summary>Forwarded upstream because an allow rule or list matched.</summary>
    Allowed = 1,
    /// <summary>Blocked by a list or rule on the question name.</summary>
    Blocked = 2,
    /// <summary>Blocked because the upstream answer contained a CNAME to a blocked name.</summary>
    BlockedCname = 3,
    /// <summary>No upstream answered (SERVFAIL returned).</summary>
    Failed = 4,
    /// <summary>The query was malformed or unsupported.</summary>
    Invalid = 5,
    /// <summary>Answered from a local DNS record.</summary>
    Local = 6,
    /// <summary>Refused because the client sent more queries per second than allowed. Logged at most once a minute per client.</summary>
    RateLimited = 7,
    /// <summary>
    /// A reverse lookup of a private address or a name without a dot, answered "doesn't exist" by Skjold because no
    /// upstream is on your own network (public resolvers can't know the answer and shouldn't learn the question).
    /// </summary>
    KeptPrivate = 8,
}

public enum DnsProtocol
{
    Udp = 0,
    Tcp = 1,
}

public sealed record QueryLogEntry(
    DateTimeOffset Timestamp,
    string Client,
    DnsProtocol Protocol,
    string Name,
    ushort Type,
    QueryStatus Status,
    byte RCode,
    FilterSource BlockSource,
    long BlockSourceId,
    string? BlockedCname,
    string? Upstream,
    double DurationMs);

public interface IQueryLogSink
{
    /// <summary>Must not block: called on the DNS hot path.</summary>
    void Write(QueryLogEntry entry);
}
