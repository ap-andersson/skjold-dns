using Skjold.Dns.Upstream;

namespace Skjold.Dns.Server;

public enum BlockingMode
{
    /// <summary>A → 0.0.0.0, AAAA → ::, other types → NODATA.</summary>
    NullAddress = 0,
    NxDomain = 1,
}

/// <summary>Runtime DNS settings, swapped atomically when configuration changes.</summary>
public sealed record DnsSettings
{
    public IReadOnlyList<UpstreamServer> Upstreams { get; init; } = [];
    public TimeSpan UpstreamTimeout { get; init; } = TimeSpan.FromSeconds(2);
    public BlockingMode BlockingMode { get; init; } = BlockingMode.NullAddress;
    public uint BlockedTtl { get; init; } = 2;
    public bool CnameInspection { get; init; } = true;
    public bool BlockingEnabled { get; init; } = true;
    /// <summary>When set and blocking is disabled, blocking comes back on at this time.</summary>
    public DateTimeOffset? BlockingDisabledUntil { get; init; }

    public bool CacheEnabled { get; init; } = true;
    public Caching.CacheOptions Cache { get; init; } = new();

    /// <summary>Refresh cached answers in the background when they're used close to expiry.</summary>
    public bool CachePrefetch { get; init; } = true;

    /// <summary>
    /// Most queries per second from one client before the rest are refused. 0 turns off both rate-limit rules
    /// (this and <see cref="MaxWaitingPerClient"/>).
    /// </summary>
    public int RateLimitPerSecond { get; init; } = DefaultRateLimitPerSecond;

    /// <summary>
    /// Only guards the CPU and the query log (the waiting cap protects the in-flight slots), so it can be generous:
    /// a few percent of what a Raspberry Pi answers from cache. Normal devices stay far below it.
    /// </summary>
    public const int DefaultRateLimitPerSecond = 1000;

    /// <summary>
    /// Most queries this instance handles at once, mostly ones waiting for an upstream (each holds a socket and a
    /// buffer of up to 4 KB). One client may hold a quarter of them (<see cref="MaxWaitingPerClient"/>).
    /// </summary>
    public int MaxConcurrentQueries { get; init; } = DefaultMaxConcurrentQueries;

    public const int DefaultMaxConcurrentQueries = 1024;

    /// <summary>The choices offered for <see cref="MaxConcurrentQueries"/>.</summary>
    public static readonly IReadOnlyList<int> MaxConcurrentQueriesChoices = [512, 1024, 2048, 4096];

    /// <summary>A quarter of <see cref="MaxConcurrentQueries"/>, so a single client can never take them all.</summary>
    public int MaxWaitingPerClient => Math.Max(1, MaxConcurrentQueries / 4);

    /// <summary>
    /// Send reverse lookups of private addresses and names without a dot only to upstreams on your own network;
    /// with none, answer "doesn't exist". See <see cref="PrivateNames"/>.
    /// </summary>
    public bool KeepPrivateQuestionsLocal { get; init; } = true;

    /// <summary>Answer Firefox's DNS-over-HTTPS check so it keeps using this DNS (<see cref="SpecialNames"/>).</summary>
    public bool StopFirefoxDoh { get; init; } = true;

    /// <summary>Answer iCloud Private Relay's check so Apple devices keep using this DNS (<see cref="SpecialNames"/>).</summary>
    public bool StopPrivateRelay { get; init; } = true;

    /// <summary>TTL on answers for local records.</summary>
    public uint LocalRecordTtl { get; init; } = 60;

    public bool IsBlockingActive(DateTimeOffset now) =>
        BlockingEnabled || (BlockingDisabledUntil is { } until && now >= until);
}

public interface IDnsSettingsProvider
{
    DnsSettings Current { get; }
}

public sealed class StaticDnsSettingsProvider(DnsSettings settings) : IDnsSettingsProvider
{
    public DnsSettings Current { get; set; } = settings;
}
