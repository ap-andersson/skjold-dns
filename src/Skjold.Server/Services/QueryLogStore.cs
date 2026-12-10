using System.Text;
using Dapper;
using Skjold.Dns.Filtering;
using Skjold.Dns.Protocol;
using Skjold.Dns.Server;
using Skjold.Server.Data;

namespace Skjold.Server.Services;

public sealed record QueryLogItem(
    long Id, DateTimeOffset Timestamp, string Client, DnsProtocol Protocol, string Name, string Type, QueryStatus Status,
    string RCode, FilterSource BlockSource, long BlockSourceId, string? BlockSourceName, string? BlockedCname,
    string? Upstream, double DurationMs, IReadOnlyList<string>? ClientNames = null);

public sealed record QueryLogPage(IReadOnlyList<QueryLogItem> Items, long? NextBefore);

public sealed record QueryLogFilter(
    int Limit = 100, long? Before = null, string? Client = null, string? Domain = null, QueryStatus[]? Status = null,
    DateTimeOffset? From = null, DateTimeOffset? To = null, IReadOnlyList<string>? Clients = null);

public sealed record StatsSummary(
    DateTimeOffset From, DateTimeOffset To, long TotalQueries, long BlockedQueries, double BlockedPercent,
    long ForwardedQueries, long CachedQueries, long LocalQueries, long FailedQueries, long UniqueDomains, long UniqueClients,
    double AverageUpstreamMs);

public sealed record TimelineBucket(DateTimeOffset Start, long Total, long Blocked, long Allowed);

/// <param name="Names">For top clients: the device's names (local records, the router), if it has any.</param>
public sealed record TopItem(string Name, long Count, IReadOnlyList<string>? Names = null);

public sealed record CountByName(string Name, long Count);

public enum TopKind
{
    Domains,
    BlockedDomains,
    Clients,
}

/// <summary>Reads the query log and computes stats with SQL aggregations.</summary>
public sealed class QueryLogStore(Database database, ConfigStore config)
{
    private const string BlockedStatuses = "(2, 3)";
    /// <summary>Answered without blocking: forwarded, allowed by a rule (both possibly from cache), or local.</summary>
    private const string AllowedStatuses = "(0, 1, 6, 8)";
    private const string UpstreamAnswered = "status IN (0, 1) AND upstream IS NOT NULL AND upstream NOT LIKE 'cache%'";

    public async Task<QueryLogPage> QueryAsync(QueryLogFilter filter, CancellationToken cancellationToken)
    {
        var limit = Math.Clamp(filter.Limit, 1, 1000);
        var sql = new StringBuilder(
            """
            SELECT id, ts, client, protocol, name, type, status, rcode, block_source AS BlockSource,
                   block_source_id AS BlockSourceId, blocked_cname AS BlockedCname, upstream, duration_ms AS DurationMs
            FROM queries WHERE 1 = 1
            """);
        var parameters = new DynamicParameters();
        if (filter.Before is { } before)
        {
            sql.Append(" AND id < @before");
            parameters.Add("before", before);
        }

        if (!string.IsNullOrWhiteSpace(filter.Client))
        {
            sql.Append(" AND client = @client");
            parameters.Add("client", filter.Client.Trim());
        }

        if (filter.Clients is { } clients)
        {
            sql.Append(" AND client IN @clients");
            parameters.Add("clients", clients);
        }

        if (!string.IsNullOrWhiteSpace(filter.Domain))
        {
            sql.Append(" AND name LIKE @domain ESCAPE '\\'");
            parameters.Add("domain", "%" + EscapeLike(filter.Domain.Trim().ToLowerInvariant()) + "%");
        }

        if (filter.Status is { Length: > 0 } statuses)
        {
            sql.Append(" AND status IN @statuses");
            parameters.Add("statuses", statuses.Select(s => (int)s).ToArray());
        }

        if (filter.From is { } from)
        {
            sql.Append(" AND ts >= @from");
            parameters.Add("from", from.ToUnixTimeMilliseconds());
        }

        if (filter.To is { } to)
        {
            sql.Append(" AND ts < @to");
            parameters.Add("to", to.ToUnixTimeMilliseconds());
        }

        sql.Append(" ORDER BY id DESC LIMIT @limit");
        parameters.Add("limit", limit + 1);

        await using var connection = await database.OpenLogAsync(cancellationToken);
        var rows = (await connection.QueryAsync<Row>(new CommandDefinition(sql.ToString(), parameters, cancellationToken: cancellationToken))).ToList();
        var hasMore = rows.Count > limit;
        var items = rows.Take(limit).Select(ToItem).ToList();
        return new QueryLogPage(items, hasMore ? items[^1].Id : null);
    }

    public async Task<StatsSummary> SummaryAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenLogAsync(cancellationToken);
        var row = await connection.QuerySingleAsync<SummaryRow>(new CommandDefinition(
            $"""
            SELECT COUNT(*) AS Total,
                   COALESCE(SUM(status IN {BlockedStatuses}), 0) AS Blocked,
                   COALESCE(SUM({UpstreamAnswered}), 0) AS Forwarded,
                   COALESCE(SUM(status IN (0, 1) AND upstream LIKE 'cache%'), 0) AS Cached,
                   COALESCE(SUM(status IN (6, 8)), 0) AS Local,
                   COALESCE(SUM(status = 4), 0) AS Failed,
                   COUNT(DISTINCT NULLIF(name, '')) AS Domains,
                   COUNT(DISTINCT NULLIF(client, '')) AS Clients,
                   COALESCE(AVG(CASE WHEN {UpstreamAnswered} THEN duration_ms END), 0) AS AvgMs
            FROM queries WHERE ts >= @from AND ts < @to
            """,
            new { from = from.ToUnixTimeMilliseconds(), to = to.ToUnixTimeMilliseconds() }, cancellationToken: cancellationToken));

        var percent = row.Total == 0 ? 0 : Math.Round(100.0 * row.Blocked / row.Total, 1);
        return new StatsSummary(from, to, row.Total, row.Blocked, percent, row.Forwarded, row.Cached, row.Local, row.Failed, row.Domains, row.Clients,
            Math.Round(row.AvgMs, 1));
    }

    public async Task<IReadOnlyList<TimelineBucket>> TimelineAsync(
        DateTimeOffset from, DateTimeOffset to, TimeSpan bucket, CancellationToken cancellationToken)
    {
        var bucketMs = (long)bucket.TotalMilliseconds;
        var start = from.ToUnixTimeMilliseconds() / bucketMs * bucketMs;
        await using var connection = await database.OpenLogAsync(cancellationToken);
        var rows = (await connection.QueryAsync<TimelineRow>(new CommandDefinition(
            $"""
            SELECT (ts / @bucketMs) * @bucketMs AS Bucket, COUNT(*) AS Total,
                   SUM(status IN {BlockedStatuses}) AS Blocked, SUM(status IN {AllowedStatuses}) AS Allowed
            FROM queries WHERE ts >= @start AND ts < @to
            GROUP BY Bucket
            """,
            new { bucketMs, start, to = to.ToUnixTimeMilliseconds() }, cancellationToken: cancellationToken)))
            .ToDictionary(r => r.Bucket);

        return BucketStarts(from, to, bucket)
            .Select(t => rows.GetValueOrDefault(t) is { } row
                ? new TimelineBucket(DateTimeOffset.FromUnixTimeMilliseconds(t), row.Total, row.Blocked, row.Allowed)
                : new TimelineBucket(DateTimeOffset.FromUnixTimeMilliseconds(t), 0, 0, 0))
            .ToList();
    }

    /// <summary>
    /// Start of every bucket (Unix ms) from the one holding <paramref name="from"/> up to <paramref name="to"/>,
    /// empty ones included, so charts get a continuous axis and instances' buckets line up.
    /// </summary>
    public static IEnumerable<long> BucketStarts(DateTimeOffset from, DateTimeOffset to, TimeSpan bucket)
    {
        var bucketMs = (long)bucket.TotalMilliseconds;
        for (var t = from.ToUnixTimeMilliseconds() / bucketMs * bucketMs; t < to.ToUnixTimeMilliseconds(); t += bucketMs)
            yield return t;
    }

    public async Task<IReadOnlyList<TopItem>> TopAsync(
        TopKind kind, DateTimeOffset from, DateTimeOffset to, int limit, CancellationToken cancellationToken)
    {
        var (column, condition) = kind switch
        {
            TopKind.Domains => ("name", $"status IN {AllowedStatuses}"),
            TopKind.BlockedDomains => ("name", $"status IN {BlockedStatuses}"),
            TopKind.Clients => ("client", "1 = 1"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        await using var connection = await database.OpenLogAsync(cancellationToken);
        var rows = await connection.QueryAsync<CountRow>(new CommandDefinition(
            $"""
            SELECT {column} AS Name, COUNT(*) AS Count FROM queries
            WHERE ts >= @from AND ts < @to AND {condition} AND {column} <> ''
            GROUP BY {column} ORDER BY Count DESC LIMIT @limit
            """,
            new { from = from.ToUnixTimeMilliseconds(), to = to.ToUnixTimeMilliseconds(), limit = Math.Clamp(limit, 1, 100) },
            cancellationToken: cancellationToken));
        return rows.Select(r => new TopItem(r.Name, r.Count)).ToList();
    }

    /// <summary>The distinct clients in the window, so stats from several instances can count shared devices once.</summary>
    public async Task<IReadOnlyList<string>> ClientNamesAsync(DateTimeOffset from, DateTimeOffset to, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenLogAsync(cancellationToken);
        var rows = await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT DISTINCT client FROM queries WHERE ts >= @from AND ts < @to AND client <> '' LIMIT @limit",
            new { from = from.ToUnixTimeMilliseconds(), to = to.ToUnixTimeMilliseconds(), limit }, cancellationToken: cancellationToken));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<CountByName>> QueryTypesAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenLogAsync(cancellationToken);
        var rows = await connection.QueryAsync<(long Type, long Count)>(new CommandDefinition(
            "SELECT type, COUNT(*) FROM queries WHERE ts >= @from AND ts < @to GROUP BY type ORDER BY 2 DESC",
            new { from = from.ToUnixTimeMilliseconds(), to = to.ToUnixTimeMilliseconds() }, cancellationToken: cancellationToken));
        return rows.Select(r => new CountByName(DnsType.ToName((ushort)r.Type), r.Count)).ToList();
    }

    public async Task<IReadOnlyList<CountByName>> UpstreamsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenLogAsync(cancellationToken);
        var rows = await connection.QueryAsync<CountRow>(new CommandDefinition(
            $"""
            SELECT CASE WHEN status IN {BlockedStatuses} THEN 'blocked'
                        WHEN upstream IS NULL THEN 'none'
                        ELSE upstream END AS Name, COUNT(*) AS Count
            FROM queries WHERE ts >= @from AND ts < @to GROUP BY 1 ORDER BY 2 DESC
            """,
            new { from = from.ToUnixTimeMilliseconds(), to = to.ToUnixTimeMilliseconds() }, cancellationToken: cancellationToken));
        return rows.Select(r => new CountByName(r.Name, r.Count)).ToList();
    }

    public string? SourceName(FilterSource source, long id) => source switch
    {
        // Left out of the log because it would name the domain (Settings → Privacy).
        _ when id == 0 && QueryLogWriter.NamesDomain(source) => null,
        FilterSource.List => config.Adlists.FirstOrDefault(a => a.Id == id) is { } a ? a.Name ?? a.Url : $"list #{id} (removed)",
        FilterSource.Rule => config.Rules.FirstOrDefault(r => r.Id == id) is { } r ? r.Value : $"rule #{id} (removed)",
        FilterSource.BuiltIn => id == SpecialNames.FirefoxDoh ? "Firefox's DNS-over-HTTPS check"
            : id == SpecialNames.PrivateRelay ? "iCloud Private Relay's check" : null,
        FilterSource.LocalRecord => config.LocalRecords.FirstOrDefault(r => r.Id == id) is { } l ? $"local record {l.Name}" : $"local record #{id} (removed)",
        _ => null,
    };

    private QueryLogItem ToItem(Row r) => new(
        r.Id, DateTimeOffset.FromUnixTimeMilliseconds(r.Ts), r.Client, (DnsProtocol)r.Protocol, r.Name, DnsType.ToName((ushort)r.Type),
        (QueryStatus)r.Status, ((DnsRCode)r.RCode).ToString().ToUpperInvariant(), (FilterSource)r.BlockSource, r.BlockSourceId,
        SourceName((FilterSource)r.BlockSource, r.BlockSourceId), r.BlockedCname, r.Upstream, r.DurationMs);

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private sealed class Row
    {
        public long Id { get; set; }
        public long Ts { get; set; }
        public string Client { get; set; } = "";
        public long Protocol { get; set; }
        public string Name { get; set; } = "";
        public long Type { get; set; }
        public long Status { get; set; }
        public long RCode { get; set; }
        public long BlockSource { get; set; }
        public long BlockSourceId { get; set; }
        public string? BlockedCname { get; set; }
        public string? Upstream { get; set; }
        public double DurationMs { get; set; }
    }

    private sealed class SummaryRow
    {
        public long Total { get; set; }
        public long Blocked { get; set; }
        public long Forwarded { get; set; }
        public long Cached { get; set; }
        public long Local { get; set; }
        public long Failed { get; set; }
        public long Domains { get; set; }
        public long Clients { get; set; }
        public double AvgMs { get; set; }
    }

    private sealed class TimelineRow
    {
        public long Bucket { get; set; }
        public long Total { get; set; }
        public long Blocked { get; set; }
        public long Allowed { get; set; }
    }

    private sealed class CountRow
    {
        public string Name { get; set; } = "";
        public long Count { get; set; }
    }
}
