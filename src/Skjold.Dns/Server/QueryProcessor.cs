using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Skjold.Dns.Caching;
using Skjold.Dns.Filtering;
using Skjold.Dns.Local;
using Skjold.Dns.Protocol;
using Skjold.Dns.Upstream;

namespace Skjold.Dns.Server;

public readonly record struct DnsRequestContext(string Client, DnsProtocol Protocol);

public interface IDnsRequestHandler
{
    /// <summary>Returns the response to send, or null to send nothing.</summary>
    Task<byte[]?> HandleAsync(ReadOnlyMemory<byte> request, DnsRequestContext context, CancellationToken cancellationToken);
}

/// <summary>
/// The heart of SkjoldDNS: parse → local records → filter → cache → forward → CNAME inspection → log.
/// </summary>
public sealed class QueryProcessor : IDnsRequestHandler
{
    public const string MeterName = "Skjold.Dns";

    private readonly FilterEngine _filter;
    private readonly IDnsSettingsProvider _settings;
    private readonly IUpstreamForwarder _forwarder;
    private readonly IQueryLogSink _log;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly Counter<long> _queries;
    private readonly Histogram<double> _duration;
    private readonly LocalRecordEngine? _localRecords;
    private readonly DnsCache? _cache;
    private readonly ClientRateLimiter _rateLimiter;

    public const string CacheUpstreamName = "cache";
    public const string LocalUpstreamName = "local";

    private readonly IDnsEvents _events;

    public QueryProcessor(
        FilterEngine filter, IDnsSettingsProvider settings, IUpstreamForwarder forwarder, IQueryLogSink log,
        IMeterFactory? meterFactory = null, ILogger<QueryProcessor>? logger = null, TimeProvider? time = null,
        LocalRecordEngine? localRecords = null, DnsCache? cache = null, IDnsEvents? events = null)
    {
        _events = events ?? NoDnsEvents.Instance;
        _localRecords = localRecords;
        _cache = cache;
        _filter = filter;
        _settings = settings;
        _forwarder = forwarder;
        _log = log;
        _logger = logger ?? NullLogger<QueryProcessor>.Instance;
        _time = time ?? TimeProvider.System;
        _rateLimiter = new ClientRateLimiter(_time);
        var meter = meterFactory?.Create(MeterName) ?? new Meter(MeterName);
        _queries = meter.CreateCounter<long>("skjold.dns.queries", description: "DNS queries handled, by status");
        _duration = meter.CreateHistogram<double>("skjold.dns.query.duration", "ms", "Time to answer a query");
    }

    public async Task<byte[]?> HandleAsync(ReadOnlyMemory<byte> request, DnsRequestContext context, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var now = _time.GetUtcNow();
        var settings = _settings.Current;

        // Before any work: a flooding client should cost as little as possible.
        if (_rateLimiter.Check(context.Client, settings.RateLimitPerSecond) is not RateLimitResult.Allowed and var limited)
            return RateLimited(request, context, now, limited, $"sends more than {settings.RateLimitPerSecond} queries per second", started);

        DnsQuery query;
        try
        {
            query = DnsQuery.Parse(request.Span);
        }
        catch (DnsFormatException)
        {
            // Don't answer garbage that isn't even a header; answer FORMERR otherwise.
            var header = request.Length >= DnsHeader.Size ? DnsHeader.Read(request.Span) : (DnsHeader?)null;
            if (header is null || header.Value.IsResponse)
                return null;
            Log(now, context, "", 0, QueryStatus.Invalid, DnsRCode.FormErr, FilterDecision.NoMatch, null, null, started);
            return DnsResponseBuilder.Error(request.Span, DnsRCode.FormErr);
        }

        var question = query.Question;
        if (query.Header.Opcode != 0)
        {
            Log(now, context, question.Name, question.Type, QueryStatus.Invalid, DnsRCode.NotImp, FilterDecision.NoMatch, null, null, started);
            return DnsResponseBuilder.Failure(request.Span, query, DnsRCode.NotImp);
        }

        // Local records come first: they are names you own, so lists and upstreams never see them.
        if (question.Class == DnsClass.IN && _localRecords?.Current.Lookup(question.Name, question.Type) is { } local)
        {
            var answer = DnsResponseBuilder.Records(request.Span, query, local.Records, settings.LocalRecordTtl, authoritative: true);
            Log(now, context, question.Name, question.Type, QueryStatus.Local, DnsRCode.NoError,
                new FilterDecision(FilterAction.None, FilterSource.LocalRecord, local.RecordId), null, LocalUpstreamName, started);
            return answer;
        }

        var blocking = settings.IsBlockingActive(now);
        var decision = blocking ? _filter.Evaluate(question.Name) : FilterDecision.NoMatch;

        if (decision.IsBlocked)
        {
            var blocked = BuildBlocked(request.Span, query, settings);
            Log(now, context, question.Name, question.Type, QueryStatus.Blocked, DnsFlags.RCode(DnsHeader.Read(blocked).Flags),
                decision, null, null, started);
            return blocked;
        }

        // Questions about your own network go only to upstreams on it (a router), never to public resolvers.
        var upstreams = settings.Upstreams;
        if (settings.KeepPrivateQuestionsLocal && PrivateNames.IsPrivateQuestion(question.Name))
        {
            upstreams = upstreams.Where(u => PrivateNames.IsPrivateAddress(u.EndPoint.Address)).ToArray();
            if (upstreams.Count == 0)
            {
                Log(now, context, question.Name, question.Type, QueryStatus.KeptPrivate, DnsRCode.NXDomain, decision, null, LocalUpstreamName, started);
                return DnsResponseBuilder.NxDomain(request.Span, query, settings.LocalRecordTtl);
            }
        }

        var inspectCnames = blocking && settings.CnameInspection && decision.Action != FilterAction.Allowed;
        var status = decision.Action == FilterAction.Allowed ? QueryStatus.Allowed : QueryStatus.Forwarded;
        var cacheKey = CacheKey.For(query);
        var useCache = settings.CacheEnabled && _cache is not null;

        if (useCache && _cache!.TryGet(cacheKey, query.Id, out var cached))
        {
            // Lists and rules may have changed since this was cached, so inspect again.
            if (inspectCnames && FindBlockedCname(cached!.CanonicalNames) is ({ } cname, var cnameDecision))
                return BlockedByCname(request.Span, query, settings, context, now, cname, cnameDecision, CacheUpstreamName, started);

            if (cached!.ShouldPrefetch && settings.CachePrefetch)
                StartPrefetch(request, query, cacheKey, settings, upstreams);

            var message = cached.Message;
            var rcode = DnsFlags.RCode(DnsHeader.Read(message).Flags);
            if (context.Protocol == DnsProtocol.Udp && message.Length > query.MaxUdpResponseSize)
                message = DnsResponseBuilder.Truncated(request.Span, query, rcode);
            Log(now, context, question.Name, question.Type, status, rcode, decision, null, CacheUpstreamName, started);
            return message;
        }

        // While the upstream is asked, the query holds one of the listener's in-flight slots; one client may not take too many.
        var limitWaiting = settings.RateLimitPerSecond > 0;
        if (limitWaiting && _rateLimiter.TryStartWaiting(context.Client, settings.MaxWaitingPerClient) is not RateLimitResult.Allowed and var full)
            return RateLimited(request, context, now, full, $"has {settings.MaxWaitingPerClient} queries waiting for an upstream", started);

        UpstreamResponse? upstream;
        try
        {
            upstream = await _forwarder.ForwardAsync(
                request, query, upstreams, context.Protocol == DnsProtocol.Tcp, settings.UpstreamTimeout, cancellationToken);
        }
        finally
        {
            if (limitWaiting)
                _rateLimiter.StopWaiting(context.Client);
        }
        if (upstream is null)
        {
            Log(now, context, question.Name, question.Type, QueryStatus.Failed, DnsRCode.ServFail, decision, null, null, started);
            return DnsResponseBuilder.Failure(request.Span, query, DnsRCode.ServFail);
        }

        var upstreamRCode = DnsRCode.NoError;
        try
        {
            var info = DnsResponseInfo.Parse(upstream.Message);
            upstreamRCode = info.RCode;
            if (useCache)
                _cache!.Store(cacheKey, upstream.Message, info, settings.Cache);
            if (inspectCnames && FindBlockedCname(info.CanonicalNames) is ({ } cname, var cnameDecision))
                return BlockedByCname(request.Span, query, settings, context, now, cname, cnameDecision, upstream.Server.ToString(), started);
        }
        catch (DnsFormatException ex)
        {
            // Pass the upstream answer through untouched; we only fail to inspect (and cache) it.
            _logger.LogDebug(ex, "Could not inspect upstream response for {Name}", question.Name);
        }

        Log(now, context, question.Name, question.Type, status, upstreamRCode, decision, null, upstream.Server.ToString(), started);
        // An answer fetched over TCP (or from an upstream that ignored the client's limit) may be too large for UDP.
        return context.Protocol == DnsProtocol.Udp && upstream.Message.Length > query.MaxUdpResponseSize
            ? DnsResponseBuilder.Truncated(request.Span, query, upstreamRCode)
            : upstream.Message;
    }

    /// <summary>
    /// Refreshes a cache entry in the background. The client already has its answer from the cache, so this is
    /// not logged as a query. If the upstream answers from its own cache with a short remaining TTL, the new entry
    /// is short-lived too; the next use near its expiry refreshes it again (by then the upstream has usually
    /// refreshed itself, e.g. Unbound's prefetch, which our early question triggers).
    /// </summary>
    private void StartPrefetch(ReadOnlyMemory<byte> request, DnsQuery query, CacheKey key, DnsSettings settings, IReadOnlyList<UpstreamServer> upstreams)
    {
        var copy = request.ToArray(); // the listener reuses its buffer once we return
        _ = Task.Run(async () =>
        {
            try
            {
                // clientUsesTcp: true lets the forwarder retry a truncated UDP answer over TCP, so the full answer is cached.
                var upstream = await _forwarder.ForwardAsync(copy, query, upstreams, true, settings.UpstreamTimeout, CancellationToken.None);
                if (upstream is null)
                    return;
                var info = DnsResponseInfo.Parse(upstream.Message);
                if (_cache!.Store(key, upstream.Message, info, settings.Cache))
                    _cache.CountPrefetch();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Prefetch of {Name} failed", query.Question.Name);
            }
        });
    }

    /// <summary>The first CNAME target that is blocked, unless an allowed one comes first.</summary>
    private (string? Name, FilterDecision Decision) FindBlockedCname(IReadOnlyList<string> canonicalNames)
    {
        foreach (var cname in canonicalNames)
        {
            var decision = _filter.Evaluate(cname);
            if (decision.Action == FilterAction.Allowed)
                return (null, decision);
            if (decision.IsBlocked)
                return (cname, decision);
        }

        return (null, FilterDecision.NoMatch);
    }

    private byte[] BlockedByCname(
        ReadOnlySpan<byte> request, DnsQuery query, DnsSettings settings, DnsRequestContext context, DateTimeOffset now,
        string cname, FilterDecision decision, string upstream, long started)
    {
        var blocked = BuildBlocked(request, query, settings);
        Log(now, context, query.Question.Name, query.Question.Type, QueryStatus.BlockedCname,
            DnsFlags.RCode(DnsHeader.Read(blocked).Flags), decision, cname, upstream, started);
        return blocked;
    }

    private static byte[] BuildBlocked(ReadOnlySpan<byte> request, DnsQuery query, DnsSettings settings) =>
        settings.BlockingMode == BlockingMode.NxDomain
            ? DnsResponseBuilder.NxDomain(request, query, settings.BlockedTtl)
            : DnsResponseBuilder.NullAddress(request, query, settings.BlockedTtl);

    private byte[]? RateLimited(
        ReadOnlyMemory<byte> request, DnsRequestContext context, DateTimeOffset now, RateLimitResult result, string reason, long started)
    {
        if (request.Length < DnsHeader.Size || DnsHeader.Read(request.Span).IsResponse)
            return null;

        if (result == RateLimitResult.RefusedAndReport)
        {
            // One entry a minute per client, so the query log shows it without filling up.
            var (name, type) = ("", (ushort)0);
            try
            {
                var question = DnsQuery.Parse(request.Span).Question;
                (name, type) = (question.Name, question.Type);
            }
            catch (DnsFormatException)
            {
            }
            _logger.LogWarning("Client {Client} {Reason}; refusing the excess", context.Client, reason);
            _events.ClientRateLimited(context.Client, reason);
            Log(now, context, name, type, QueryStatus.RateLimited, DnsRCode.Refused, FilterDecision.NoMatch, null, null, started);
        }
        else
        {
            _queries.Add(1, new KeyValuePair<string, object?>("status", "ratelimited"));
        }

        return DnsResponseBuilder.Error(request.Span, DnsRCode.Refused);
    }

    private void Log(
        DateTimeOffset timestamp, DnsRequestContext context, string name, ushort type, QueryStatus status, DnsRCode rcode,
        FilterDecision decision, string? blockedCname, string? upstream, long started)
    {
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var statusTag = new KeyValuePair<string, object?>("status", status.ToString().ToLowerInvariant());
        _queries.Add(1, statusTag);
        _duration.Record(elapsed, statusTag);

        var hasSource = status is QueryStatus.Blocked or QueryStatus.BlockedCname or QueryStatus.Allowed or QueryStatus.Local;
        _log.Write(new QueryLogEntry(
            timestamp, context.Client, context.Protocol, name, type, status, (byte)rcode,
            hasSource ? decision.Source : FilterSource.None,
            hasSource ? decision.SourceId : 0,
            blockedCname, upstream, Math.Round(elapsed, 3)));
    }
}
