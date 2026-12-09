using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Options;
using Skjold.Server.Data;
using Skjold.Server.Sync;

namespace Skjold.Server.Services;

/// <summary>An instance whose numbers are in an <see cref="OverviewStats"/>, or that was asked and didn't answer.</summary>
public sealed record OverviewSource(Guid Id, string Name, bool Included, string? Error);

/// <summary>Everything the overview page shows, for one instance or several added together.</summary>
public sealed record OverviewStats(
    StatsSummary Summary,
    IReadOnlyList<TimelineBucket> Timeline,
    IReadOnlyList<TopItem> TopDomains,
    IReadOnlyList<TopItem> TopBlocked,
    IReadOnlyList<TopItem> TopClients,
    IReadOnlyList<CountByName> QueryTypes,
    IReadOnlyList<CountByName> Upstreams,
    IReadOnlyList<OverviewSource> Sources,
    IReadOnlyList<string>? ClientNames = null);

/// <summary>
/// Stats for this instance, another one, or the whole group. Each instance keeps its own query log;
/// other instances are asked over HTTP with this instance's member credential, and the answers are added up.
/// </summary>
public sealed class GroupStats(
    QueryLogStore store, ConfigStore config, MemberStore members, IHttpClientFactory httpClientFactory,
    IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> jsonOptions, ILogger<GroupStats> logger)
{
    /// <summary>How many entries of each top list are fetched per instance before adding up; exact unless a list is very long.</summary>
    public const int MergeTopLimit = 100;
    private const int ClientNamesLimit = 10_000;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(4);

    public Guid SelfId => config.InstanceId;

    public bool IsMember(Guid id) => members.Members.Any(m => m.InstanceId == id);

    public async Task<OverviewStats> LocalAsync(
        DateTimeOffset from, DateTimeOffset to, TimeSpan bucket, int topLimit, bool withClientNames, CancellationToken ct) =>
        new(
            await store.SummaryAsync(from, to, ct),
            await store.TimelineAsync(from, to, bucket, ct),
            await store.TopAsync(TopKind.Domains, from, to, topLimit, ct),
            await store.TopAsync(TopKind.BlockedDomains, from, to, topLimit, ct),
            await store.TopAsync(TopKind.Clients, from, to, topLimit, ct),
            await store.QueryTypesAsync(from, to, ct),
            await store.UpstreamsAsync(from, to, ct),
            [new OverviewSource(config.InstanceId, config.Local.Name, true, null)],
            withClientNames ? await store.ClientNamesAsync(from, to, ClientNamesLimit, ct) : null);

    /// <summary>One other instance. When it can't be asked, the numbers are empty and the source says why.</summary>
    public async Task<OverviewStats> MemberAsync(Guid id, DateTimeOffset from, DateTimeOffset to, TimeSpan bucket, int topLimit, CancellationToken ct)
    {
        var member = members.Members.First(m => m.InstanceId == id);
        var (stats, error) = await FetchAsync(member, from, to, bucket, topLimit, withClientNames: false, ct);
        return stats is not null
            ? stats with { Sources = [new OverviewSource(member.InstanceId, member.Name, true, null)] }
            : Empty(from, to, bucket) with { Sources = [new OverviewSource(member.InstanceId, member.Name, false, error)] };
    }

    /// <summary>This instance and every other one, asked at the same time and added up.</summary>
    public async Task<OverviewStats> AllAsync(DateTimeOffset from, DateTimeOffset to, TimeSpan bucket, int topLimit, CancellationToken ct)
    {
        var others = members.Members;
        if (others.Count == 0)
            return await LocalAsync(from, to, bucket, topLimit, withClientNames: false, ct);

        var local = LocalAsync(from, to, bucket, MergeTopLimit, withClientNames: true, ct);
        var remote = others.Select(m => FetchAsync(m, from, to, bucket, MergeTopLimit, withClientNames: true, ct)).ToList();
        await Task.WhenAll(remote.Cast<Task>().Append(local));

        var parts = new List<OverviewStats> { local.Result };
        var sources = new List<OverviewSource>(local.Result.Sources);
        for (var i = 0; i < others.Count; i++)
        {
            var (stats, error) = remote[i].Result;
            sources.Add(new OverviewSource(others[i].InstanceId, others[i].Name, stats is not null, error));
            if (stats is not null)
                parts.Add(stats);
        }

        return Merge(parts, from, to, topLimit) with { Sources = sources };
    }

    /// <summary>Adds several instances' stats together.</summary>
    public static OverviewStats Merge(IReadOnlyList<OverviewStats> parts, DateTimeOffset from, DateTimeOffset to, int topLimit)
    {
        var summaries = parts.Select(p => p.Summary).ToList();
        long Sum(Func<StatsSummary, long> value) => summaries.Sum(value);

        var total = Sum(s => s.TotalQueries);
        var blocked = Sum(s => s.BlockedQueries);
        var forwarded = Sum(s => s.ForwardedQueries);
        // A device that asked two instances is one device: count the union when every instance sent its list.
        var clients = parts.All(p => p.ClientNames is not null)
            ? parts.SelectMany(p => p.ClientNames!).Distinct().LongCount()
            : summaries.Max(s => s.UniqueClients);
        var summary = new StatsSummary(
            from, to, total, blocked, total == 0 ? 0 : Math.Round(100.0 * blocked / total, 1),
            forwarded, Sum(s => s.CachedQueries), Sum(s => s.LocalQueries), Sum(s => s.FailedQueries),
            // Domains can repeat across instances and aren't sent; the largest count is a lower bound.
            summaries.Max(s => s.UniqueDomains), clients,
            forwarded == 0 ? 0 : Math.Round(summaries.Sum(s => s.AverageUpstreamMs * s.ForwardedQueries) / forwarded, 1));

        var timeline = parts.SelectMany(p => p.Timeline)
            .GroupBy(b => b.Start)
            .Select(g => new TimelineBucket(g.Key, g.Sum(b => b.Total), g.Sum(b => b.Blocked), g.Sum(b => b.Allowed)))
            .OrderBy(b => b.Start)
            .ToList();

        return new OverviewStats(
            summary, timeline,
            Top(parts.Select(p => p.TopDomains), topLimit),
            Top(parts.Select(p => p.TopBlocked), topLimit),
            Top(parts.Select(p => p.TopClients), topLimit),
            Counts(parts.Select(p => p.QueryTypes)),
            Counts(parts.Select(p => p.Upstreams)),
            []);
    }

    private static List<TopItem> Top(IEnumerable<IReadOnlyList<TopItem>> lists, int limit) =>
        lists.SelectMany(l => l)
            .GroupBy(i => i.Name)
            .Select(g => new TopItem(g.Key, g.Sum(i => i.Count)))
            .OrderByDescending(i => i.Count).ThenBy(i => i.Name, StringComparer.Ordinal)
            .Take(limit)
            .ToList();

    private static List<CountByName> Counts(IEnumerable<IReadOnlyList<CountByName>> lists) =>
        lists.SelectMany(l => l)
            .GroupBy(i => i.Name)
            .Select(g => new CountByName(g.Key, g.Sum(i => i.Count)))
            .OrderByDescending(i => i.Count).ThenBy(i => i.Name, StringComparer.Ordinal)
            .ToList();

    private static OverviewStats Empty(DateTimeOffset from, DateTimeOffset to, TimeSpan bucket)
    {
        var bucketMs = (long)bucket.TotalMilliseconds;
        var timeline = new List<TimelineBucket>();
        for (var t = from.ToUnixTimeMilliseconds() / bucketMs * bucketMs; t < to.ToUnixTimeMilliseconds(); t += bucketMs)
            timeline.Add(new TimelineBucket(DateTimeOffset.FromUnixTimeMilliseconds(t), 0, 0, 0));
        return new OverviewStats(new StatsSummary(from, to, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0), timeline, [], [], [], [], [], []);
    }

    private async Task<(OverviewStats? Stats, string? Error)> FetchAsync(
        Member member, DateTimeOffset from, DateTimeOffset to, TimeSpan bucket, int topLimit, bool withClientNames, CancellationToken ct)
    {
        if (member.Url is null)
            return (null, "Its address isn't known");
        if (config.MemberCredential is null)
            return (null, "This instance has no group credential");

        var query = $"instance=self&from={Uri.EscapeDataString(from.ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}" +
                    $"&bucketSeconds={(long)bucket.TotalSeconds}&limit={topLimit}&clientNames={(withClientNames ? "true" : "false")}";
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{member.Url.TrimEnd('/')}/api/stats/overview?{query}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.MemberCredential);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);
        try
        {
            using var response = await httpClientFactory.CreateClient(SyncService.HttpClientName).SendAsync(request, timeout.Token);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return (null, "It doesn't accept this instance (removed from the group?)");
            if (response.StatusCode == HttpStatusCode.NotFound)
                return (null, "It runs an older version without combined stats");
            if (!response.IsSuccessStatusCode)
                return (null, $"It answered {(int)response.StatusCode}");
            var stats = await response.Content.ReadFromJsonAsync<OverviewStats>(jsonOptions.Value.SerializerOptions, timeout.Token);
            return stats is null ? (null, "It sent an empty answer") : (stats, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, "It didn't answer in time");
        }
        catch (HttpRequestException e)
        {
            logger.LogDebug(e, "Stats from {Member} failed", member.Name);
            return (null, "Can't reach it");
        }
        catch (System.Text.Json.JsonException)
        {
            return (null, "It sent an answer this instance doesn't understand");
        }
    }
}
