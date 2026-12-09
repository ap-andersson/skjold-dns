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
