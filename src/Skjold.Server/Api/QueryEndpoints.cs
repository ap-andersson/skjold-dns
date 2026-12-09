using Skjold.Dns.Filtering;
using Skjold.Dns.Server;
using Skjold.Server.Data;
using Skjold.Server.Services;

namespace Skjold.Server.Api;

public static class QueryEndpoints
{
    public static void MapQueryEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/check", (string domain, FilterEngine engine, ConfigStore config, QueryLogStore store, TimeProvider time) =>
        {
            var normalized = DomainValidator.Normalize(domain);
            if (normalized is null)
                return ApiExtensions.ValidationError("domain", "Not a valid domain");

            var snapshot = engine.Current;
            var decision = snapshot.Evaluate(normalized);
            var matches = snapshot.EvaluateAll(normalized)
                .Select(m => new CheckMatch(m.Action, m.Source, m.SourceId, store.SourceName(m.Source, m.SourceId)))
                .ToList();
            var settings = config.Settings;
            var active = settings.BlockingEnabled || (settings.BlockingDisabledUntil is { } until && time.GetUtcNow() >= until);
            return Results.Ok(new CheckResponse(normalized, decision.Action, active, matches));
        }).Produces<CheckResponse>().ProducesValidationProblem().WithTags("Tools").WithSummary("Would this domain be blocked, and by which lists and rules?");

        app.MapGet("/api/querylog", async (
                int? limit, long? before, string? client, string? domain, string? status, DateTimeOffset? from, DateTimeOffset? to,
                QueryLogStore store, CancellationToken cancellationToken) =>
            {
                QueryStatus[]? statuses = null;
                if (!string.IsNullOrWhiteSpace(status))
                {
                    var parsed = status.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(s => Enum.TryParse<QueryStatus>(s, ignoreCase: true, out var v) ? v : (QueryStatus?)null).ToArray();
                    if (parsed.Any(p => p is null))
                        return ApiExtensions.ValidationError("status", $"Use any of: {string.Join(", ", Enum.GetNames<QueryStatus>())}");
                    statuses = parsed.Select(p => p!.Value).ToArray();
                }

                var page = await store.QueryAsync(new QueryLogFilter(limit ?? 100, before, client, domain, statuses, from, to), cancellationToken);
                return Results.Ok(page);
            })
            .Produces<QueryLogPage>().ProducesValidationProblem()
            .WithTags("Query log")
            .WithSummary("Newest first. Page with ?before=<nextBefore>. status is a comma-separated list.");

        app.MapPost("/api/querylog/cleanup", async (LogCleanupInput input, ConfigStore config, QueryLogCleaner cleaner, CancellationToken cancellationToken) =>
            {
                var cleanup = await config.AddLogCleanupAsync(input.Kind);
                await cleaner.RunPendingAsync(cancellationToken);
                return Results.Ok(cleanup);
            })
            .GroupWrite().Produces<LogCleanup>()
            .WithTags("Query log")
            .WithSummary("Clear the query log, or remove domains (and clients) from it, on every instance. Offline instances do it when they're back.");

        var stats = app.MapGroup("/api/stats").WithTags("Stats");

        stats.MapGet("/overview", async (
                string? instance, int? hours, DateTimeOffset? from, DateTimeOffset? to, int? bucketSeconds, int? limit, bool? clientNames,
                GroupStats group, TimeProvider time, CancellationToken ct) =>
            {
                // Another instance asking for its part passes the exact window, so the buckets line up.
                var window = from is { } f && to is { } t && f < t ? (From: f, To: t) : ApiExtensions.Window(time, hours);
                var bucket = bucketSeconds is > 0
                    ? TimeSpan.FromSeconds(bucketSeconds.Value)
                    : (window.To - window.From) switch
                    {
                        var span when span <= TimeSpan.FromHours(1) => TimeSpan.FromMinutes(1),
                        var span when span <= TimeSpan.FromHours(24) => TimeSpan.FromMinutes(10),
                        _ => TimeSpan.FromMinutes(60),
                    };
                if ((window.To - window.From) / bucket > 1000)
                    bucket = (window.To - window.From) / 1000;
                var top = Math.Clamp(limit ?? 10, 1, GroupStats.MergeTopLimit);

                if (instance is null or "self" || (Guid.TryParse(instance, out var self) && self == group.SelfId))
                    return Results.Ok(await group.LocalAsync(window.From, window.To, bucket, top, clientNames == true, ct));
                if (instance == "all")
                    return Results.Ok(await group.AllAsync(window.From, window.To, bucket, top, ct));
                if (Guid.TryParse(instance, out var id) && group.IsMember(id))
                    return Results.Ok(await group.MemberAsync(id, window.From, window.To, bucket, top, ct));
                return ApiExtensions.ValidationError("instance", "Use self, all, or the id of an instance in the group");
            })
            .Produces<OverviewStats>().ProducesValidationProblem()
            .WithSummary("Everything the overview shows, for this instance (default), another one by id, or all of them added up");

        stats.MapGet("/summary", (int? hours, QueryLogStore store, TimeProvider time, CancellationToken ct) =>
        {
            var (from, to) = ApiExtensions.Window(time, hours);
            return store.SummaryAsync(from, to, ct);
        }).WithSummary("Totals for the last N hours (default 24)");

        stats.MapGet("/timeline", (int? hours, int? bucketMinutes, QueryLogStore store, TimeProvider time, CancellationToken ct) =>
        {
            var (from, to) = ApiExtensions.Window(time, hours);
            var bucket = TimeSpan.FromMinutes(Math.Clamp(bucketMinutes ?? 10, 1, 24 * 60));
            // Keep responses reasonable: at most ~1000 buckets.
            if ((to - from) / bucket > 1000)
                bucket = (to - from) / 1000;
            return store.TimelineAsync(from, to, bucket, ct);
        }).WithSummary("Queries over time, in buckets (default 10 minutes)");

        stats.MapGet("/top", (TopKind? kind, int? hours, int? limit, QueryLogStore store, TimeProvider time, CancellationToken ct) =>
        {
            var (from, to) = ApiExtensions.Window(time, hours);
            return store.TopAsync(kind ?? TopKind.Domains, from, to, limit ?? 10, ct);
        }).WithSummary("Top domains, blocked domains or clients");

        stats.MapGet("/query-types", (int? hours, QueryLogStore store, TimeProvider time, CancellationToken ct) =>
        {
            var (from, to) = ApiExtensions.Window(time, hours);
            return store.QueryTypesAsync(from, to, ct);
        }).WithSummary("Queries per record type");

        stats.MapGet("/upstreams", (int? hours, QueryLogStore store, TimeProvider time, CancellationToken ct) =>
        {
            var (from, to) = ApiExtensions.Window(time, hours);
            return store.UpstreamsAsync(from, to, ct);
        }).WithSummary("Where answers came from (upstream, or blocked)");
    }
}
