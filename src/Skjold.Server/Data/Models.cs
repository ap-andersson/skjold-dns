using System.Text.Json.Serialization;
using Skjold.Dns.Filtering;
using Skjold.Dns.Server;

namespace Skjold.Server.Data;

public enum InstanceRole
{
    Primary = 0,
    Replica = 1,
}

/// <summary>Settings that are the same on every instance and are synced from the primary.</summary>
public sealed record SyncedSettings
{
    public IReadOnlyList<string> Upstreams { get; init; } = ["1.1.1.1", "9.9.9.9"];
    public int UpstreamTimeoutMs { get; init; } = 2000;
    public BlockingMode BlockingMode { get; init; } = BlockingMode.NullAddress;
    public int BlockedTtl { get; init; } = 2;
    public bool CnameInspection { get; init; } = true;
    public bool BlockingEnabled { get; init; } = true;
    public DateTimeOffset? BlockingDisabledUntil { get; init; }
    public int AdlistUpdateIntervalHours { get; init; } = 24;
    public bool CacheEnabled { get; init; } = true;
    /// <summary>Maximum number of cached answers.</summary>
    public int CacheSize { get; init; } = 10_000;
    /// <summary>Keep answers at least this long, even if their TTL is shorter (0 = respect the TTL).</summary>
    public int CacheMinTtl { get; init; }
    /// <summary>Never keep answers longer than this.</summary>
    public int CacheMaxTtl { get; init; } = 86_400;
    /// <summary>Refresh popular answers in the background shortly before they expire.</summary>
    public bool CachePrefetch { get; init; } = true;
    /// <summary>Reverse lookups of private addresses and names without a dot go only to upstreams on your own network.</summary>
    public bool KeepPrivateQuestionsLocal { get; init; } = true;
    /// <summary>Answer Firefox's check so it uses this DNS instead of its own DNS over HTTPS.</summary>
    public bool StopFirefoxDoh { get; init; } = true;
    /// <summary>Answer iCloud Private Relay's check so Apple devices use this DNS instead of the relay.</summary>
    public bool StopPrivateRelay { get; init; } = true;
    /// <summary>Most queries per second from one client; the rest are refused (0 = no limit).</summary>
    public int RateLimitPerSecond { get; init; } = DnsSettings.DefaultRateLimitPerSecond;
    /// <summary>What the query log records about each question.</summary>
    public QueryLogPrivacy QueryLogPrivacy { get; init; } = QueryLogPrivacy.Everything;

    /// <summary>Blocking is on, or was paused and the pause is over.</summary>
    public bool IsBlockingActive(DateTimeOffset now) =>
        BlockingEnabled || (BlockingDisabledUntil is { } until && now >= until);
}

/// <summary>How much the query log keeps. Counts, times, statuses and answers are always kept.</summary>
public enum QueryLogPrivacy
{
    /// <summary>Record everything.</summary>
    Everything,
    /// <summary>Record without the domain names (also the alias a block was found behind).</summary>
    HideDomains,
    /// <summary>Record without the domain names and without who asked.</summary>
    HideDomainsAndClients,
}

/// <summary>What a query log cleanup removes.</summary>
public enum LogCleanupKind
{
    /// <summary>Delete every entry (the overview's numbers start over too).</summary>
    ClearAll,
    /// <summary>Keep the entries but blank their domain names.</summary>
    RemoveDomains,
    /// <summary>Keep the entries but blank their domain names and clients.</summary>
    RemoveDomainsAndClients,
}

/// <summary>A cleanup asked for on some instance. Synced, so every instance cleans its own log once.</summary>
public sealed record LogCleanup(long Id, LogCleanupKind Kind, DateTimeOffset RequestedAt);

/// <summary>Settings that belong to one instance and are never synced.</summary>
public sealed record LocalSettings
{
    public string Name { get; init; } = Environment.MachineName.ToLowerInvariant();
    public InstanceRole Role { get; init; } = InstanceRole.Primary;
    /// <summary>Base URL of the primary, e.g. http://192.168.1.2. Set when joining; only used by replicas.</summary>
    public string? PrimaryUrl { get; init; }
    /// <summary>The primary's instance id. Only used by replicas.</summary>
    public Guid? PrimaryId { get; init; }
    /// <summary>How other instances and browsers can reach this instance, e.g. http://192.168.1.3:8080. Optional.</summary>
    public string? PublicUrl { get; init; }
    public int QueryLogRetentionDays { get; init; } = 7;
    /// <summary>Most DNS queries this instance handles at once; one of <see cref="DnsSettings.MaxConcurrentQueriesChoices"/>.</summary>
    public int MaxConcurrentQueries { get; init; } = DnsSettings.DefaultMaxConcurrentQueries;
}

public sealed record Adlist
{
    public long Id { get; init; }
    public required string Url { get; init; }
    public string? Name { get; init; }
    public ListType Type { get; init; } = ListType.Block;
    public bool Enabled { get; init; } = true;
    public DateTimeOffset AddedAt { get; init; }
}

public enum AdlistUpdateStatus
{
    Pending = 0,
    Ok = 1,
    NotModified = 2,
    Error = 3,
}

/// <summary>Per-instance download state of an adlist (not synced).</summary>
public sealed record AdlistState
{
    public long AdlistId { get; init; }
    public string Url { get; init; } = "";
    public AdlistUpdateStatus Status { get; init; }
    public string? Message { get; init; }
    public DateTimeOffset? LastAttempt { get; init; }
    public DateTimeOffset? LastSuccess { get; init; }
    public int Entries { get; init; }
    public int InvalidLines { get; init; }
    [JsonIgnore] public string? ETag { get; init; }
    [JsonIgnore] public string? LastModified { get; init; }
}

public sealed record Rule
{
    public long Id { get; init; }
    public ListType Type { get; init; }
    public RuleMatch Match { get; init; }
    public required string Value { get; init; }
    public bool Enabled { get; init; } = true;
    public string? Comment { get; init; }
    public DateTimeOffset AddedAt { get; init; }
}

/// <summary>A local DNS record: a name that answers with an address (A for IPv4, AAAA for IPv6).</summary>
public sealed record LocalDnsRecord
{
    public long Id { get; init; }
    public required string Name { get; init; }
    public required string Address { get; init; }
    public bool Enabled { get; init; } = true;
    public string? Comment { get; init; }
    public DateTimeOffset AddedAt { get; init; }
    public string Type => System.Net.IPAddress.TryParse(Address, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? "AAAA" : "A";
}

/// <summary>Everything a replica needs to mirror the primary, including the group's password and API key hashes.</summary>
public sealed record ConfigSnapshot(
    Guid InstanceId, string InstanceName, long Version, SyncedSettings Settings,
    IReadOnlyList<Adlist> Adlists, IReadOnlyList<Rule> Rules, IReadOnlyList<LocalDnsRecord>? LocalRecords = null,
    Skjold.Server.Auth.SyncedAuth? Auth = null, GroupInfo? Group = null, IReadOnlyList<LogCleanup>? LogCleanups = null)
{
    public string ETag => $"\"{InstanceId:N}-{Version}\"";
}

/// <summary>
/// The group: <see cref="Term"/> goes up with every promotion (the highest term's primary wins), and every
/// instance's member entry, so any instance can check the others' credentials after a promotion.
/// </summary>
public sealed record GroupInfo(long Term, IReadOnlyList<SyncedMember> Members);

public sealed record SyncedMember(Guid InstanceId, string Name, string? Url, byte[] SecretHash, DateTimeOffset JoinedAt, string? Fingerprint = null);

/// <summary>On a primary that was replaced while it was away: who took over.</summary>
public sealed record SupersededInfo(Guid PrimaryId, string Name, string? Url, long Term, DateTimeOffset Since);
