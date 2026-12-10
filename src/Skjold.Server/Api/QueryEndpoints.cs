using Skjold.Dns.Filtering;
using Skjold.Dns.Server;
using Skjold.Server.Data;
using Skjold.Server.Services;

namespace Skjold.Server.Api;

public static class QueryEndpoints
{
    public static void MapQueryEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/check", (string domain, FilterEngine engine, ConfigStore config, QueryLogStore store, TimeProvider time,
            IDnsSettingsProvider dns) =>
        {
            var normalized = DomainValidator.Normalize(domain);
            if (normalized is null)
                return ApiExtensions.ValidationError("domain", "Not a valid domain");

            var snapshot = engine.Current;
            var decision = snapshot.Evaluate(normalized);
            var matches = snapshot.EvaluateAll(normalized)
                .Select(m => new CheckMatch(m.Action, m.Source, m.SourceId, store.SourceName(m.Source, m.SourceId)))
                .ToList();
            // Firefox's and iCloud Private Relay's checks come before lists and rules (and work while blocking is paused).
            if (SpecialNames.Match(normalized, dns.Current) is { } special)
            {
                matches.Insert(0, new CheckMatch(FilterAction.Blocked, FilterSource.BuiltIn, special, store.SourceName(FilterSource.BuiltIn, special)));
                decision = new FilterDecision(FilterAction.Blocked, FilterSource.BuiltIn, special);
            }
            return Results.Ok(new CheckResponse(normalized, decision.Action, config.Settings.IsBlockingActive(time.GetUtcNow()), matches));
        }).Produces<CheckResponse>().ProducesValidationProblem().WithTags("Tools").WithSummary("Would this domain be blocked, and by which lists and rules?");

        app.MapGet("/api/querylog", async (
                int? limit, long? before, string? client, string? domain, string? status, DateTimeOffset? from, DateTimeOffset? to,
                QueryLogStore store, ClientNames names, TimeProvider time, CancellationToken cancellationToken) =>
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

                // Not an address: find the devices whose name contains it.
                IReadOnlyList<string>? clients = null;
                if (!string.IsNullOrWhiteSpace(client) && !System.Net.IPAddress.TryParse(client.Trim(), out _))
                {
                    var known = await store.ClientNamesAsync(DateTimeOffset.UnixEpoch, time.GetUtcNow().AddMinutes(1), 10_000, cancellationToken);
                    clients = await names.MatchingAsync(known, client.Trim(), cancellationToken);
                    client = null;
                }

                var page = await store.QueryAsync(new QueryLogFilter(limit ?? 100, before, client, domain, statuses, from, to, clients), cancellationToken);
                var found = await names.NamesAsync(page.Items.Select(i => i.Client), cancellationToken);
                return Results.Ok(page with { Items = page.Items.Select(i => i with { ClientNames = found.GetValueOrDefault(i.Client) }).ToList() });
            })
            .Produces<QueryLogPage>().ProducesValidationProblem()
            .WithTags("Query log")
            .WithSummary("Newest first. Page with ?before=<nextBefore>. status is a comma-separated list. client is an address, or part of a device's name.");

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
                GroupStats group, ClientNames names, TimeProvider time, CancellationToken ct) =>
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

                OverviewStats stats;
                if (instance is null or "self" || (Guid.TryParse(instance, out var self) && self == group.SelfId))
                    stats = await group.LocalAsync(window.From, window.To, bucket, top, clientNames == true, ct);
                else if (instance == "all")
                    stats = await group.AllAsync(window.From, window.To, bucket, top, ct);
                else if (Guid.TryParse(instance, out var id) && group.IsMember(id))
                    stats = await group.MemberAsync(id, window.From, window.To, bucket, top, ct);
                else
                    return ApiExtensions.ValidationError("instance", "Use self, all, or the id of an instance in the group");

                // Names are looked up by the instance showing them (the instances share a network).
                var found = await names.NamesAsync(stats.TopClients.Select(c => c.Name), ct);
                return Results.Ok(stats with { TopClients = stats.TopClients.Select(c => c with { Names = found.GetValueOrDefault(c.Name) }).ToList() });
            })
            .Produces<OverviewStats>().ProducesValidationProblem()
            .WithSummary("Everything the overview shows, for this instance (default), another one by id, or all of them added up");

        stats.MapGet("/summary", (int? hours, QueryLogStore store, TimeProvider time, CancellationToken ct) =>
        {
            var (from, to) = ApiExtensions.Window(time, hours);
            return store.SummaryAsync(from, to, ct);
        }).WithSummary("Totals for the last N hours (default 24). Handy for widgets; the overview has everything else.");
    }
}
