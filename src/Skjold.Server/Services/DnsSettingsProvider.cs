using Skjold.Dns.Caching;
using Skjold.Dns.Server;
using Skjold.Dns.Upstream;
using Skjold.Server.Data;

namespace Skjold.Server.Services;

/// <summary>Translates stored settings into the DNS core's <see cref="DnsSettings"/>.</summary>
public sealed class DnsSettingsProvider : IDnsSettingsProvider
{
    private readonly ConfigStore _config;
    private volatile DnsSettings _current;

    public DnsSettingsProvider(ConfigStore config, DnsCache cache)
    {
        _config = config;
        _current = Build(config.Settings);
        _config.Changed += change =>
        {
            if ((change & ConfigChange.Settings) == 0)
                return;
            var previous = _current;
            _current = Build(_config.Settings);
            // Answers from other upstreams, or kept under other TTL rules, shouldn't be served any more.
            if (!previous.Upstreams.SequenceEqual(_current.Upstreams) || previous.Cache != _current.Cache || !_current.CacheEnabled)
                cache.Clear();
        };
    }

    public DnsSettings Current => _current;

    private static DnsSettings Build(SyncedSettings settings) => new()
    {
        Upstreams = settings.Upstreams.Select(u => UpstreamServer.TryParse(u, out var s) ? s : null).OfType<UpstreamServer>().ToArray(),
        UpstreamTimeout = TimeSpan.FromMilliseconds(Math.Clamp(settings.UpstreamTimeoutMs, 100, 30_000)),
        BlockingMode = settings.BlockingMode,
        BlockedTtl = (uint)Math.Max(0, settings.BlockedTtl),
        CnameInspection = settings.CnameInspection,
        BlockingEnabled = settings.BlockingEnabled,
        BlockingDisabledUntil = settings.BlockingDisabledUntil,
        CacheEnabled = settings.CacheEnabled,
        CachePrefetch = settings.CachePrefetch,
        Cache = new CacheOptions(
            MaxEntries: Math.Max(0, settings.CacheSize),
            MinTtl: (uint)Math.Max(0, settings.CacheMinTtl),
            MaxTtl: (uint)Math.Max(0, settings.CacheMaxTtl)),
    };
}
