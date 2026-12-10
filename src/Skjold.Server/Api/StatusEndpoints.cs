using System.Reflection;
using Skjold.Dns.Caching;
using Skjold.Dns.Filtering;
using Skjold.Dns.Local;
using Skjold.Dns.Server;
using Skjold.Dns.Upstream;
using Skjold.Server.Data;
using Skjold.Server.Services;

namespace Skjold.Server.Api;

public static class StatusEndpoints
{
    private static readonly DateTimeOffset StartedAt = DateTimeOffset.UtcNow;

    public static readonly string AppVersion =
        typeof(StatusEndpoints).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? "0.0.0";

    public static void MapStatusEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api").WithTags("Status");

        group.MapGet("/status", (ConfigStore config, FilterEngine engine, FilterService filter, AdlistUpdater updater,
            QueryLogWriter log, DnsHostedService dns, TimeProvider time, DnsCache cache, LocalRecordEngine local) =>
        {
            var settings = config.Settings;
            return new StatusResponse(
                AppVersion,
                StartedAt,
                new InstanceSummary(config.InstanceId, config.Local.Name, config.Local.Role, config.Version),
                new BlockingStatus(settings.IsBlockingActive(time.GetUtcNow()), settings.BlockingEnabled, settings.BlockingDisabledUntil),
                new FilterStatus(
                    engine.Current.BlockedDomainCount,
                    config.Adlists.Count(a => a.Enabled),
                    config.Rules.Count(r => r.Enabled),
                    filter.LastBuild,
                    Math.Round(filter.LastBuildDuration.TotalMilliseconds, 1)),
                updater.IsUpdating,
                log.Dropped,
                new DnsListenerStatus(dns.Listener is not null, dns.Listener?.UdpEndPoint?.Port),
                CacheStatusOf(cache, settings),
                local.Current.Count);
        }).WithSummary("Overall instance status");

        group.MapGet("/cache", (DnsCache cache, ConfigStore config) => CacheStatusOf(cache, config.Settings))
            .WithTags("Cache").WithSummary("Response cache statistics for this instance");

        group.MapDelete("/cache", (DnsCache cache, ConfigStore config) =>
        {
            cache.Clear();
            return CacheStatusOf(cache, config.Settings);
        }).WithTags("Cache").WithSummary("Empty this instance's response cache (also allowed on replicas)");

        group.MapGet("/upstreams", (UpstreamHealth health, IDnsSettingsProvider settings) => health.Status(settings.Current.Upstreams))
            .WithSummary("How each upstream answers this instance: up, down (skipped for now) or not asked yet, with its average response time");

        group.MapPost("/blocking", async (BlockingRequest request, ConfigStore config, TimeProvider time, EventLog events) =>
        {
            if (request.DurationSeconds is <= 0)
                return ApiExtensions.ValidationError("durationSeconds", "Must be positive");
            var until = !request.Enabled && request.DurationSeconds is { } seconds ? time.GetUtcNow().AddSeconds(seconds) : (DateTimeOffset?)null;
            await config.UpdateSettingsAsync(config.Settings with { BlockingEnabled = request.Enabled, BlockingDisabledUntil = until });
            events.Info("Blocking", request.Enabled
                ? "Blocking turned on."
                : request.DurationSeconds is { } pause
                    ? $"Blocking paused for {Duration(TimeSpan.FromSeconds(pause))} on every instance."
                    : "Blocking turned off on every instance until it's turned back on.");
            var settings = config.Settings;
            return Results.Ok(new BlockingStatus(settings.IsBlockingActive(time.GetUtcNow()), settings.BlockingEnabled, settings.BlockingDisabledUntil));
        }).GroupWrite().Produces<BlockingStatus>().WithSummary("Enable or disable blocking, optionally for a limited time");
    }

    private static string Duration(TimeSpan span) =>
        span.TotalHours >= 1 ? $"{span.TotalHours:0.#} hours" : span.TotalMinutes >= 1 ? $"{span.TotalMinutes:0.#} minutes" : $"{span.TotalSeconds:0} seconds";

    private static CacheStatus CacheStatusOf(DnsCache cache, SyncedSettings settings)
    {
        var stats = cache.Stats;
        return new CacheStatus(settings.CacheEnabled, stats.Entries, settings.CacheSize, stats.Hits, stats.Misses,
            Math.Round(stats.HitRate, 3), stats.Evictions, settings.CachePrefetch, stats.Prefetches);
    }
}
