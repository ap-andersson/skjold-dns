using System.Net;
using ARSoft.Tools.Net;
using ARSoft.Tools.Net.Dns;
using Microsoft.Extensions.Time.Testing;
using Skjold.Dns.Caching;
using Skjold.Dns.Protocol;

namespace Skjold.Dns.Tests;

public class CacheTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly DnsCache _cache;
    private readonly CacheOptions _options = new();

    public CacheTests() => _cache = new DnsCache(_time);

    private static (DnsQuery Query, byte[] Response) Answer(string name, int ttl, bool edns = false)
    {
        var queryBytes = ArSoft.Query(name, edns: edns);
        var request = ArSoft.Decode(queryBytes);
        var response = request.CreateResponseInstance();
        response.AnswerRecords.Add(new ARecord(request.Questions[0].Name, ttl, IPAddress.Parse("192.0.2.7")));
        return (DnsQuery.Parse(queryBytes), ArSoft.Encode(response));
    }

    private bool Store(DnsQuery query, byte[] response, CacheOptions? options = null) =>
        _cache.Store(CacheKey.For(query), response, DnsResponseInfo.Parse(response), options ?? _options);

    [Fact]
    public void Serves_copy_with_new_id_and_counted_down_ttl_until_expiry()
    {
        var (query, response) = Answer("www.example.com", 300);
        Assert.True(Store(query, response));

        _time.Advance(TimeSpan.FromSeconds(100));
        Assert.True(_cache.TryGet(CacheKey.For(query), 0xBEEF, out var hit));
        var message = ArSoft.Decode(hit!.Message);
        Assert.Equal(0xBEEF, message.TransactionID);
        Assert.Equal(200, message.AnswerRecords.Single().TimeToLive);

        _time.Advance(TimeSpan.FromSeconds(200));
        Assert.False(_cache.TryGet(CacheKey.For(query), 1, out _));
        Assert.Equal(1, _cache.Stats.Entries); // kept for a stale answer
        Assert.Equal(1, _cache.Stats.Hits);
        Assert.Equal(1, _cache.Stats.Misses);
    }

    [Fact]
    public void An_expired_answer_is_kept_a_day_for_when_no_upstream_answers()
    {
        var (query, response) = Answer("www.example.com", 300);
        Assert.True(Store(query, response));
        _time.Advance(TimeSpan.FromHours(5));

        Assert.False(_cache.TryGet(CacheKey.For(query), 1, out _));
        Assert.True(_cache.TryGetStale(CacheKey.For(query), 0xCAFE, out var stale));
        var message = ArSoft.Decode(stale!.Message);
        Assert.Equal(0xCAFE, message.TransactionID);
        Assert.Equal((int)DnsCache.StaleTtl, message.AnswerRecords.Single().TimeToLive);
        Assert.Equal(1, _cache.Stats.StaleAnswers);

        _time.Advance(TimeSpan.FromSeconds(DnsCache.StaleForSeconds));
        Assert.False(_cache.TryGetStale(CacheKey.For(query), 1, out _));
        Assert.False(_cache.TryGet(CacheKey.For(query), 1, out _));
        Assert.Equal(0, _cache.Stats.Entries);
    }

    [Fact]
    public void Clamps_to_min_and_max_ttl()
    {
        var (query, response) = Answer("short.example.com", 5);
        Assert.True(Store(query, response, new CacheOptions(MinTtl: 300)));
        _time.Advance(TimeSpan.FromSeconds(60));
        Assert.True(_cache.TryGet(CacheKey.For(query), 1, out var hit));
        Assert.Equal(240, ArSoft.Decode(hit!.Message).AnswerRecords.Single().TimeToLive);

        var (longQuery, longResponse) = Answer("long.example.com", 100_000);
        Assert.True(Store(longQuery, longResponse, new CacheOptions(MaxTtl: 600)));
        _time.Advance(TimeSpan.FromSeconds(601));
        Assert.False(_cache.TryGet(CacheKey.For(longQuery), 1, out _));
    }

    [Fact]
    public void Zero_ttl_is_not_cached() => Assert.False(Store(Answer("zero.example.com", 0).Query, Answer("zero.example.com", 0).Response));

    [Fact]
    public void Nxdomain_is_cached_for_the_soa_negative_ttl()
    {
        var queryBytes = ArSoft.Query("missing.example.com");
        var request = ArSoft.Decode(queryBytes);
        var response = request.CreateResponseInstance();
        response.ReturnCode = ReturnCode.NxDomain;
        response.AuthorityRecords.Add(new SoaRecord(DomainName.Parse("example.com"), 3600, DomainName.Parse("ns.example.com"),
            DomainName.Parse("hostmaster.example.com"), 1, 7200, 900, 1209600, 120));
        var bytes = ArSoft.Encode(response);
        var query = DnsQuery.Parse(queryBytes);

        Assert.True(Store(query, bytes));
        _time.Advance(TimeSpan.FromSeconds(119));
        Assert.True(_cache.TryGet(CacheKey.For(query), 1, out var hit));
        Assert.Equal(ReturnCode.NxDomain, ArSoft.Decode(hit!.Message).ReturnCode);
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.False(_cache.TryGet(CacheKey.For(query), 1, out _));
    }

    [Fact]
    public void Negative_answers_without_soa_servfail_and_truncated_are_not_cached()
    {
        var queryBytes = ArSoft.Query("x.example.com");
        var query = DnsQuery.Parse(queryBytes);
        var request = ArSoft.Decode(queryBytes);

        var nx = request.CreateResponseInstance();
        nx.ReturnCode = ReturnCode.NxDomain;
        Assert.False(Store(query, ArSoft.Encode(nx)));

        var fail = request.CreateResponseInstance();
        fail.ReturnCode = ReturnCode.ServerFailure;
        Assert.False(Store(query, ArSoft.Encode(fail)));

        var truncated = request.CreateResponseInstance();
        truncated.IsTruncated = true;
        truncated.AnswerRecords.Add(new ARecord(request.Questions[0].Name, 300, IPAddress.Loopback));
        Assert.False(Store(query, ArSoft.Encode(truncated)));
    }

    [Fact]
    public void Edns_and_plain_queries_are_cached_separately()
    {
        var (plain, plainResponse) = Answer("both.example.com", 300);
        var (edns, _) = Answer("both.example.com", 300, edns: true);
        Store(plain, plainResponse);
        Assert.NotEqual(CacheKey.For(plain), CacheKey.For(edns));
        Assert.False(_cache.TryGet(CacheKey.For(edns), 1, out _));
        Assert.True(_cache.TryGet(CacheKey.For(plain), 1, out _));
    }

    [Fact]
    public void Evicts_least_recently_used_when_full()
    {
        var options = new CacheOptions(MaxEntries: 10);
        var queries = Enumerable.Range(0, 10).Select(i => Answer($"d{i}.example.com", 300)).ToList();
        foreach (var (query, response) in queries)
        {
            Store(query, response, options);
            _time.Advance(TimeSpan.FromMilliseconds(10));
        }

        // Touch d0 so it is the most recently used, then overflow.
        Assert.True(_cache.TryGet(CacheKey.For(queries[0].Query), 1, out _));
        var (extra, extraResponse) = Answer("extra.example.com", 300);
        Store(extra, extraResponse, options);

        Assert.True(_cache.Stats.Entries <= 10);
        Assert.True(_cache.Stats.Evictions >= 1);
        Assert.True(_cache.TryGet(CacheKey.For(queries[0].Query), 1, out _));
        Assert.True(_cache.TryGet(CacheKey.For(extra), 1, out _));
        Assert.False(_cache.TryGet(CacheKey.For(queries[1].Query), 1, out _));
    }

    [Fact]
    public void Prefetch_is_offered_once_in_the_last_tenth_of_the_lifetime()
    {
        var (query, response) = Answer("www.example.com", 100);
        Store(query, response);
        var key = CacheKey.For(query);

        _time.Advance(TimeSpan.FromSeconds(89));
        Assert.True(_cache.TryGet(key, 1, out var early));
        Assert.False(early!.ShouldPrefetch);

        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.True(_cache.TryGet(key, 1, out var due));
        Assert.True(due!.ShouldPrefetch);
        Assert.True(_cache.TryGet(key, 1, out var again));
        Assert.False(again!.ShouldPrefetch); // someone is already refreshing it

        // A refreshed entry starts over.
        Store(query, response);
        _time.Advance(TimeSpan.FromSeconds(95));
        Assert.True(_cache.TryGet(key, 1, out var refreshed));
        Assert.True(refreshed!.ShouldPrefetch);
    }

    [Fact]
    public void Clear_empties_the_cache()
    {
        var (query, response) = Answer("www.example.com", 300);
        Store(query, response);
        _cache.Clear();
        Assert.Equal(0, _cache.Stats.Entries);
        Assert.False(_cache.TryGet(CacheKey.For(query), 1, out _));
    }

    [Fact]
    public void Query_edns_details_are_parsed()
    {
        var plain = DnsQuery.Parse(ArSoft.Query("a.example.com"));
        Assert.Null(plain.Edns);
        Assert.Equal(512, plain.MaxUdpResponseSize);

        var message = new DnsMessage { TransactionID = 1, IsQuery = true, IsEDnsEnabled = true, IsDnsSecOk = true };
        message.EDnsOptions!.UdpPayloadSize = 1232;
        message.Questions.Add(new ARSoft.Tools.Net.Dns.DnsQuestion(DomainName.Parse("a.example.com"), RecordType.A, RecordClass.INet));
        var edns = DnsQuery.Parse(ArSoft.Encode(message));
        Assert.Equal(new EdnsInfo(1232, true), edns.Edns);
        Assert.Equal(1232, edns.MaxUdpResponseSize);
    }
}
