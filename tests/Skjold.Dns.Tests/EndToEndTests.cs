using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using ARSoft.Tools.Net.Dns;
using Skjold.Dns.Caching;
using Skjold.Dns.Filtering;
using Skjold.Dns.Local;
using Skjold.Dns.Protocol;
using Skjold.Dns.Server;
using Skjold.Dns.Upstream;

namespace Skjold.Dns.Tests;

/// <summary>
/// Runs a real SkjoldDNS listener in front of a fake upstream (itself a <see cref="DnsListener"/>)
/// and talks to it over real UDP and TCP sockets on localhost.
/// </summary>
public sealed class EndToEndTests : IAsyncLifetime
{
    private DnsListener _upstream = null!;
    private DnsListener _server = null!;
    private readonly ListLog _log = new();
    private readonly FilterEngine _filter = new();
    private StaticDnsSettingsProvider _settings = null!;
    private readonly FakeUpstream _fakeUpstream = new();
    private readonly LocalRecordEngine _local = new();
    private readonly Microsoft.Extensions.Time.Testing.FakeTimeProvider _time = new();
    private readonly DnsCache _cache;

    public EndToEndTests() => _cache = new DnsCache(_time);

    public async ValueTask InitializeAsync()
    {
        _upstream = new DnsListener(_fakeUpstream, new DnsListenerOptions { Address = IPAddress.Loopback, Port = 0 });
        _upstream.Start();

        _filter.Swap(new FilterSnapshot(
            [CompiledList.FromParseResult(1, ListType.Block, ListParser.Parse("ads.example.com\n||bad.example^"))],
            [new DomainRule(7, ListType.Allow, RuleMatch.Exact, "fine.bad.example")]));

        _settings = new StaticDnsSettingsProvider(new DnsSettings
        {
            Upstreams = [new UpstreamServer(_upstream.UdpEndPoint!)],
            UpstreamTimeout = TimeSpan.FromSeconds(1),
        });

        _local.Swap(new LocalRecordSet([
            new LocalRecord(1, "nas.home.example", IPAddress.Parse("10.0.0.5")),
            new LocalRecord(2, "local.bad.example", IPAddress.Parse("10.0.0.99")),
        ]));
        var processor = new QueryProcessor(_filter, _settings, new UpstreamForwarder(), _log, localRecords: _local, cache: _cache);
        _server = new DnsListener(processor, new DnsListenerOptions { Address = IPAddress.Loopback, Port = 0 });
        _server.Start();
        await Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        await _upstream.DisposeAsync();
    }

    [Fact]
    public async Task Stopping_twice_is_harmless()
    {
        // The host can stop its services twice while shutting down (seen on a slow CI runner).
        var listener = new DnsListener(_fakeUpstream, new DnsListenerOptions { Address = IPAddress.Loopback, Port = 0 });
        listener.Start();
        await listener.DisposeAsync();
        await listener.DisposeAsync();
    }

    [Fact]
    public async Task Forwards_allowed_queries()
    {
        var response = await QueryUdp("www.example.com");
        var record = Assert.IsType<ARecord>(response.AnswerRecords.Single());
        Assert.Equal(IPAddress.Parse("192.0.2.1"), record.Address);
        Assert.Equal(QueryStatus.Forwarded, _log.Single().Status);
    }

    [Fact]
    public async Task Blocks_listed_domains_with_null_address()
    {
        var response = await QueryUdp("ads.example.com");
        Assert.Equal(IPAddress.Any, Assert.IsType<ARecord>(response.AnswerRecords.Single()).Address);
        var entry = _log.Single();
        Assert.Equal(QueryStatus.Blocked, entry.Status);
        Assert.Equal(FilterSource.List, entry.BlockSource);
        Assert.Equal(1, entry.BlockSourceId);
    }

    [Fact]
    public async Task Blocks_with_nxdomain_when_configured()
    {
        _settings.Current = _settings.Current with { BlockingMode = BlockingMode.NxDomain };
        var response = await QueryUdp("x.bad.example");
        Assert.Equal(ReturnCode.NxDomain, response.ReturnCode);
    }

    [Fact]
    public async Task Allow_rule_beats_wildcard_block()
    {
        var response = await QueryUdp("fine.bad.example");
        Assert.Equal(IPAddress.Parse("192.0.2.1"), Assert.IsType<ARecord>(response.AnswerRecords.Single()).Address);
        Assert.Equal(QueryStatus.Allowed, _log.Single().Status);
    }

    [Fact]
    public async Task Blocks_cname_to_blocked_domain()
    {
        var response = await QueryUdp("cloaked.example.com");
        Assert.Equal(IPAddress.Any, Assert.IsType<ARecord>(response.AnswerRecords.Single()).Address);
        var entry = _log.Single();
        Assert.Equal(QueryStatus.BlockedCname, entry.Status);
        Assert.Equal("tracker.bad.example", entry.BlockedCname);
    }

    [Fact]
    public async Task Disabled_blocking_forwards_everything()
    {
        _settings.Current = _settings.Current with { BlockingEnabled = false };
        var response = await QueryUdp("ads.example.com");
        Assert.Equal(IPAddress.Parse("192.0.2.1"), Assert.IsType<ARecord>(response.AnswerRecords.Single()).Address);
    }

    [Fact]
    public async Task Disabled_blocking_with_expired_timer_blocks_again()
    {
        _settings.Current = _settings.Current with { BlockingEnabled = false, BlockingDisabledUntil = DateTimeOffset.UtcNow.AddSeconds(-1) };
        var response = await QueryUdp("ads.example.com");
        Assert.Equal(IPAddress.Any, Assert.IsType<ARecord>(response.AnswerRecords.Single()).Address);
    }

    [Fact]
    public async Task Servfail_when_upstream_is_down()
    {
        using var dead = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        dead.Bind(new IPEndPoint(IPAddress.Loopback, 0)); // bound but never answers
        _settings.Current = _settings.Current with
        {
            Upstreams = [new UpstreamServer((IPEndPoint)dead.LocalEndPoint!)],
            UpstreamTimeout = TimeSpan.FromMilliseconds(200),
        };

        var response = await QueryUdp("www.example.com");
        Assert.Equal(ReturnCode.ServerFailure, response.ReturnCode);
        Assert.Equal(QueryStatus.Failed, _log.Single().Status);
    }

    [Fact]
    public async Task Falls_over_to_second_upstream()
    {
        using var dead = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        dead.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        _settings.Current = _settings.Current with
        {
            Upstreams = [new UpstreamServer((IPEndPoint)dead.LocalEndPoint!), new UpstreamServer(_upstream.UdpEndPoint!)],
            UpstreamTimeout = TimeSpan.FromMilliseconds(200),
        };

        var response = await QueryUdp("www.example.com");
        Assert.Single(response.AnswerRecords);
    }

    [Fact]
    public async Task Answers_over_tcp_and_retries_truncated_upstream_over_tcp()
    {
        var response = await QueryTcp("big.example.com");
        Assert.Equal(40, response.AnswerRecords.Count);
    }

    [Fact]
    public async Task Udp_client_gets_truncated_answer_passed_through()
    {
        var response = await QueryUdp("big.example.com");
        Assert.True(response.IsTruncated);
    }

    [Fact]
    public async Task An_upstream_answer_larger_than_the_client_allows_is_fetched_over_tcp()
    {
        // The client allows 512 bytes; the upstream sends ~700 over UDP. Skjold fetches it over TCP and caches it,
        // and the UDP client gets a truncated answer, so it asks again over TCP.
        var overUdp = await QueryUdp("rude.example.com");
        Assert.True(overUdp.IsTruncated);
        Assert.Equal(2, _fakeUpstream.Count("rude.example.com")); // UDP, then TCP

        var overTcp = await QueryTcp("rude.example.com");
        Assert.Equal(40, overTcp.AnswerRecords.Count);
        Assert.Equal(2, _fakeUpstream.Count("rude.example.com")); // from the cache
    }

    [Fact]
    public async Task When_no_place_is_free_udp_queries_are_dropped_and_tcp_gets_servfail()
    {
        var places = 0;
        var processor = new QueryProcessor(_filter, _settings, new UpstreamForwarder(), _log);
        await using var full = new DnsListener(processor, new DnsListenerOptions
        {
            Address = IPAddress.Loopback, Port = 0, MaxConcurrentQueries = () => places,
        });
        full.Start();

        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Connect(full.UdpEndPoint!);
        await udp.SendAsync(ArSoft.Query("www.example.com"), TestContext.Current.CancellationToken);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        wait.CancelAfter(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await udp.ReceiveAsync(wait.Token));

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(full.TcpEndPoint!, TestContext.Current.CancellationToken);
        var stream = tcp.GetStream();
        await DnsTcp.WriteMessageAsync(stream, ArSoft.Query("www.example.com"), TestContext.Current.CancellationToken);
        var busy = await DnsTcp.ReadMessageAsync(stream, TestContext.Current.CancellationToken);
        Assert.Equal(DnsRCode.ServFail, DnsHeader.Read(busy!).RCode);

        // The limit is read for every query, so a new value applies right away.
        places = 1;
        await udp.SendAsync(ArSoft.Query("www.example.com"), TestContext.Current.CancellationToken);
        var answer = await udp.ReceiveAsync(TestContext.Current.CancellationToken);
        Assert.Equal(DnsRCode.NoError, DnsHeader.Read(answer.Buffer).RCode);
    }

    [Fact]
    public async Task Garbage_gets_formerr_or_nothing()
    {
        using var client = new UdpClient(AddressFamily.InterNetwork);
        client.Connect(_server.UdpEndPoint!);
        await client.SendAsync(new byte[] { 0, 5, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0xC0 }, TestContext.Current.CancellationToken);
        var result = await client.ReceiveAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.Equal(DnsRCode.FormErr, DnsHeader.Read(result.Buffer).RCode);
    }

    [Fact]
    public async Task Second_query_is_answered_from_cache()
    {
        await QueryUdp("www.example.com");
        var second = await QueryUdp("www.example.com", expectedLogEntries: 2);
        Assert.Equal(IPAddress.Parse("192.0.2.1"), Assert.IsType<ARecord>(second.AnswerRecords.Single()).Address);
        Assert.Equal(1, _fakeUpstream.Count("www.example.com"));
        Assert.Equal(QueryProcessor.CacheUpstreamName, _log.All.Last().Upstream);
    }

    [Fact]
    public async Task Answer_used_near_expiry_is_refreshed_in_the_background()
    {
        await QueryUdp("www.example.com"); // fake upstream TTL: 60 s
        _time.Advance(TimeSpan.FromSeconds(55));
        var nearExpiry = await QueryUdp("www.example.com", expectedLogEntries: 2);
        Assert.Equal(5, nearExpiry.AnswerRecords.Single().TimeToLive);
        Assert.Equal(QueryProcessor.CacheUpstreamName, _log.All.Last().Upstream);

        await WaitUntil(() => _cache.Stats.Prefetches == 1);
        Assert.Equal(2, _fakeUpstream.Count("www.example.com"));

        // Past the old expiry the refreshed answer is still served from the cache.
        _time.Advance(TimeSpan.FromSeconds(30));
        var later = await QueryUdp("www.example.com", expectedLogEntries: 3);
        Assert.Equal(30, later.AnswerRecords.Single().TimeToLive);
        Assert.Equal(QueryProcessor.CacheUpstreamName, _log.All.Last().Upstream);
        Assert.Equal(3, _log.All.Count); // the background refresh isn't a client query
    }

    [Fact]
    public async Task Prefetch_can_be_turned_off()
    {
        _settings.Current = _settings.Current with { CachePrefetch = false };
        await QueryUdp("www.example.com");
        _time.Advance(TimeSpan.FromSeconds(55));
        await QueryUdp("www.example.com", expectedLogEntries: 2);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Equal(1, _fakeUpstream.Count("www.example.com"));
        Assert.Equal(0, _cache.Stats.Prefetches);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 50 && !condition(); i++)
            await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.True(condition(), "Condition not met in time");
    }

    [Fact]
    public async Task Cache_can_be_turned_off()
    {
        _settings.Current = _settings.Current with { CacheEnabled = false };
        await QueryUdp("www.example.com");
        await QueryUdp("www.example.com", expectedLogEntries: 2);
        Assert.Equal(2, _fakeUpstream.Count("www.example.com"));
    }

    [Fact]
    public async Task Cached_cname_answer_is_inspected_again_after_lists_change()
    {
        _filter.Swap(FilterSnapshot.Empty);
        var first = await QueryUdp("cloaked.example.com");
        Assert.Equal(IPAddress.Parse("192.0.2.66"), first.AnswerRecords.OfType<ARecord>().Single().Address);

        _filter.Swap(new FilterSnapshot([CompiledList.FromParseResult(1, ListType.Block, ListParser.Parse("tracker.bad.example"))], []));
        var second = await QueryUdp("cloaked.example.com", expectedLogEntries: 2);
        Assert.Equal(IPAddress.Any, Assert.IsType<ARecord>(second.AnswerRecords.Single()).Address);
        Assert.Equal(QueryStatus.BlockedCname, _log.All.Last().Status);
        Assert.Equal(1, _fakeUpstream.Count("cloaked.example.com"));
    }

    [Fact]
    public async Task Large_cached_answer_is_truncated_for_small_udp_clients()
    {
        var overTcp = await QueryTcp("big.example.com"); // fills the cache with a 40-record answer
        Assert.Equal(40, overTcp.AnswerRecords.Count);
        var overUdp = await QueryUdp("big.example.com", expectedLogEntries: 2);
        Assert.True(overUdp.IsTruncated);
        Assert.Empty(overUdp.AnswerRecords);
        Assert.Equal(QueryProcessor.CacheUpstreamName, _log.All.Last().Upstream);
    }

    [Fact]
    public async Task Local_records_are_answered_authoritatively_and_beat_blocking()
    {
        var nas = await QueryUdp("nas.home.example");
        Assert.True(nas.IsAuthoritiveAnswer);
        Assert.Equal(IPAddress.Parse("10.0.0.5"), Assert.IsType<ARecord>(nas.AnswerRecords.Single()).Address);
        Assert.Equal(QueryStatus.Local, _log.Single().Status);

        var blockedName = await QueryUdp("local.bad.example", expectedLogEntries: 2);
        Assert.Equal(IPAddress.Parse("10.0.0.99"), Assert.IsType<ARecord>(blockedName.AnswerRecords.Single()).Address);

        var reverse = await QueryUdp("5.0.0.10.in-addr.arpa", RecordType.Ptr, expectedLogEntries: 3);
        Assert.Equal("nas.home.example.", Assert.IsType<PtrRecord>(reverse.AnswerRecords.Single()).PointerDomainName.ToString());

        var nodata = await QueryUdp("nas.home.example", RecordType.Aaaa, expectedLogEntries: 4);
        Assert.Equal(ReturnCode.NoError, nodata.ReturnCode);
        Assert.Empty(nodata.AnswerRecords);
        Assert.Equal(0, _fakeUpstream.Count("nas.home.example"));
    }

    [Theory]
    [InlineData("use-application-dns.net", SpecialNames.FirefoxDoh)]
    [InlineData("mask.icloud.com", SpecialNames.PrivateRelay)]
    [InlineData("mask-h2.icloud.com", SpecialNames.PrivateRelay)]
    public async Task Firefox_and_private_relay_checks_are_told_the_name_does_not_exist(string name, long check)
    {
        // Also while blocking is paused, or a pause would send those devices elsewhere until their next check.
        _settings.Current = _settings.Current with { BlockingEnabled = false };
        var response = await QueryUdp(name);
        Assert.Equal(ReturnCode.NxDomain, response.ReturnCode);
        var entry = _log.Single();
        Assert.Equal((QueryStatus.Blocked, FilterSource.BuiltIn, check), (entry.Status, entry.BlockSource, entry.BlockSourceId));
        Assert.Equal(0, _fakeUpstream.Count(name));
    }

    [Fact]
    public async Task The_firefox_and_private_relay_checks_can_be_let_through()
    {
        _settings.Current = _settings.Current with { StopFirefoxDoh = false, StopPrivateRelay = false };
        Assert.Single((await QueryUdp("use-application-dns.net")).AnswerRecords);
        Assert.Single((await QueryUdp("mask.icloud.com", expectedLogEntries: 2)).AnswerRecords);
        Assert.All(_log.All, e => Assert.Equal(QueryStatus.Forwarded, e.Status));
    }

    [Fact]
    public async Task Identical_questions_at_the_same_time_ask_the_upstream_once()
    {
        var token = TestContext.Current.CancellationToken;
        var asks = Enumerable.Range(0, 10).Select(async i =>
        {
            using var client = new UdpClient(AddressFamily.InterNetwork);
            client.Connect(_server.UdpEndPoint!);
            await client.SendAsync(ArSoft.Query("slow.example.com", id: (ushort)(100 + i)), token);
            var result = await client.ReceiveAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
            return ArSoft.Decode(result.Buffer);
        }).ToList();

        var answers = await Task.WhenAll(asks);
        Assert.Equal(Enumerable.Range(100, 10).Select(i => (ushort)i), answers.Select(a => a.TransactionID).Order());
        Assert.All(answers, a => Assert.Single(a.AnswerRecords));
        Assert.Equal(1, _fakeUpstream.Count("slow.example.com"));
        await _log.WaitForEntries(10);
        Assert.Equal(10, _log.All.Count(e => e.Upstream == _upstream.UdpEndPoint!.ToString()));
    }

    [Fact]
    public async Task Answers_spell_the_name_the_way_it_was_asked()
    {
        await QueryUdp("www.example.com");
        var cached = await QueryUdp("WwW.ExAmPlE.CoM", expectedLogEntries: 2);
        Assert.Equal(QueryProcessor.CacheUpstreamName, _log.All[1].Upstream);
        Assert.Equal("WwW.ExAmPlE.CoM.", cached.Questions.Single().Name.ToString());
        Assert.Equal("WwW.ExAmPlE.CoM.", cached.AnswerRecords.Single().Name.ToString()); // compressed: points at the question
    }

    [Fact]
    public async Task An_old_answer_is_given_when_no_upstream_answers()
    {
        await QueryUdp("www.example.com");
        _time.Advance(TimeSpan.FromMinutes(10)); // the 60 s answer has expired
        using var dead = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        dead.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        _settings.Current = _settings.Current with
        {
            Upstreams = [new UpstreamServer((IPEndPoint)dead.LocalEndPoint!)],
            UpstreamTimeout = TimeSpan.FromMilliseconds(200),
        };

        var response = await QueryUdp("www.example.com", expectedLogEntries: 2);
        Assert.Equal(ReturnCode.NoError, response.ReturnCode);
        Assert.Equal((int)DnsCache.StaleTtl, Assert.IsType<ARecord>(response.AnswerRecords.Single()).TimeToLive);
        Assert.Equal((QueryStatus.Forwarded, QueryProcessor.StaleCacheUpstreamName), (_log.All[1].Status, _log.All[1].Upstream));

        var unknown = await QueryUdp("never-seen.example.com", expectedLogEntries: 3);
        Assert.Equal(ReturnCode.ServerFailure, unknown.ReturnCode);
    }

    [Fact]
    public async Task A_servfail_from_one_upstream_is_asked_again_at_the_next()
    {
        await using var failing = new DnsListener(new ServFailUpstream(), new DnsListenerOptions { Address = IPAddress.Loopback, Port = 0 });
        failing.Start();
        _settings.Current = _settings.Current with
        {
            Upstreams = [new UpstreamServer(failing.UdpEndPoint!), new UpstreamServer(_upstream.UdpEndPoint!)],
        };

        // The first upstream is picked at random, so ask a few times.
        for (var i = 0; i < 6; i++)
        {
            var response = await QueryUdp($"n{i}.example.com", expectedLogEntries: i + 1);
            Assert.Equal(ReturnCode.NoError, response.ReturnCode);
            Assert.Single(response.AnswerRecords);
        }
    }

    [Fact]
    public async Task A_failure_is_remembered_for_a_few_seconds_instead_of_asking_again()
    {
        var servFail = new ServFailUpstream();
        await using var failing = new DnsListener(servFail, new DnsListenerOptions { Address = IPAddress.Loopback, Port = 0 });
        failing.Start();
        _settings.Current = _settings.Current with { Upstreams = [new UpstreamServer(failing.UdpEndPoint!)] };

        Assert.Equal(ReturnCode.ServerFailure, (await QueryUdp("broken.example.com")).ReturnCode);
        Assert.Equal(ReturnCode.ServerFailure, (await QueryUdp("broken.example.com", expectedLogEntries: 2)).ReturnCode);
        Assert.Equal(1, servFail.Asked);
        Assert.Equal((QueryStatus.Failed, QueryProcessor.CacheUpstreamName), (_log.All[1].Status, _log.All[1].Upstream));

        _time.Advance(DnsCache.FailureFor);
        await QueryUdp("broken.example.com", expectedLogEntries: 3);
        Assert.Equal(2, servFail.Asked);
    }

    [Fact]
    public async Task An_upstream_silent_only_on_dead_names_is_slow_not_down()
    {
        await using var picky = new DnsListener(new SilentOnDeadNamesUpstream(), new DnsListenerOptions { Address = IPAddress.Loopback, Port = 0 });
        picky.Start();
        var server = new UpstreamServer(picky.UdpEndPoint!);
        var health = new UpstreamHealth();
        var forwarder = new UpstreamForwarder(health: health);
        var token = TestContext.Current.CancellationToken;

        // Nothing else is asked meanwhile, so only the root check can tell it's alive.
        for (var i = 0; i < 3; i++)
        {
            var query = ArSoft.Query($"dead{i}.example.com");
            Assert.Null(await forwarder.ForwardAsync(query, DnsQuery.Parse(query), [server], false, TimeSpan.FromMilliseconds(300), token));
        }

        var status = health.Status([server]).Single();
        Assert.Equal((UpstreamState.Up, 3L), (status.State, status.Failed));
    }

    [Fact]
    public async Task A_lost_question_is_sent_again_before_the_timeout()
    {
        using var lossy = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        lossy.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var token = TestContext.Current.CancellationToken;
        var answering = Task.Run(async () =>
        {
            var buffer = new byte[1500];
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            await lossy.ReceiveFromAsync(buffer, from, token); // "lost"
            var second = await lossy.ReceiveFromAsync(buffer, from, token);
            var query = ArSoft.Decode(buffer[..second.ReceivedBytes]);
            var response = query.CreateResponseInstance();
            response.AnswerRecords.Add(new ARecord(query.Questions[0].Name, 60, IPAddress.Parse("192.0.2.9")));
            await lossy.SendToAsync(ArSoft.Encode(response), second.RemoteEndPoint, token);
        }, token);
        _settings.Current = _settings.Current with
        {
            Upstreams = [new UpstreamServer((IPEndPoint)lossy.LocalEndPoint!)],
            UpstreamTimeout = TimeSpan.FromSeconds(2),
        };

        var started = System.Diagnostics.Stopwatch.StartNew();
        var answer = await QueryUdp("lossy.example.com");
        Assert.Equal(IPAddress.Parse("192.0.2.9"), Assert.IsType<ARecord>(answer.AnswerRecords.Single()).Address);
        Assert.InRange(started.Elapsed, TimeSpan.FromMilliseconds(900), TimeSpan.FromMilliseconds(1900));
        await answering;
    }

    [Fact]
    public async Task Questions_on_one_tcp_connection_are_answered_as_soon_as_each_is_ready()
    {
        var token = TestContext.Current.CancellationToken;
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(_server.TcpEndPoint!, token);
        var stream = client.GetStream();
        await DnsTcp.WriteMessageAsync(stream, ArSoft.Query("slow.example.com", id: 1), token);
        await DnsTcp.WriteMessageAsync(stream, ArSoft.Query("www.example.com", id: 2), token);

        var first = ArSoft.Decode((await DnsTcp.ReadMessageAsync(stream, token).WaitAsync(TimeSpan.FromSeconds(5), token))!);
        var second = ArSoft.Decode((await DnsTcp.ReadMessageAsync(stream, token).WaitAsync(TimeSpan.FromSeconds(5), token))!);
        Assert.Equal((2, 1), (first.TransactionID, second.TransactionID));
    }

    private async Task<DnsMessage> QueryUdp(string name, RecordType type = RecordType.A, int expectedLogEntries = 1)
    {
        using var client = new UdpClient(AddressFamily.InterNetwork);
        client.Connect(_server.UdpEndPoint!);
        await client.SendAsync(ArSoft.Query(name, type), TestContext.Current.CancellationToken);
        var result = await client.ReceiveAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await _log.WaitForEntries(expectedLogEntries);
        return ArSoft.Decode(result.Buffer);
    }

    private async Task<DnsMessage> QueryTcp(string name)
    {
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(_server.TcpEndPoint!, TestContext.Current.CancellationToken);
        var stream = client.GetStream();
        await DnsTcp.WriteMessageAsync(stream, ArSoft.Query(name), TestContext.Current.CancellationToken);
        var response = await DnsTcp.ReadMessageAsync(stream, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        return ArSoft.Decode(response!);
    }

    private sealed class ListLog : IQueryLogSink
    {
        private readonly ConcurrentQueue<QueryLogEntry> _entries = new();
        public void Write(QueryLogEntry entry) => _entries.Enqueue(entry);
        public QueryLogEntry Single() => Assert.Single(_entries);
        public IReadOnlyList<QueryLogEntry> All => _entries.ToArray();

        public async Task WaitForEntries(int count)
        {
            for (var i = 0; i < 100 && _entries.Count < count; i++)
                await Task.Delay(10);
        }
    }

    /// <summary>Never answers names starting with "dead" (a resolver chasing a dead domain); answers everything else.</summary>
    private sealed class SilentOnDeadNamesUpstream : IDnsRequestHandler
    {
        public Task<byte[]?> HandleAsync(ReadOnlyMemory<byte> request, DnsRequestContext context, CancellationToken cancellationToken)
        {
            var query = ArSoft.Decode(request.ToArray());
            if (query.Questions[0].Name.ToString().StartsWith("dead"))
                return Task.FromResult<byte[]?>(null);
            return Task.FromResult<byte[]?>(ArSoft.Encode(query.CreateResponseInstance()));
        }
    }

    /// <summary>Answers SERVFAIL to everything, like a resolver that can't reach anything.</summary>
    private sealed class ServFailUpstream : IDnsRequestHandler
    {
        private int _asked;
        public int Asked => Volatile.Read(ref _asked);

        public Task<byte[]?> HandleAsync(ReadOnlyMemory<byte> request, DnsRequestContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _asked);
            var response = ArSoft.Decode(request.ToArray()).CreateResponseInstance();
            response.ReturnCode = ReturnCode.ServerFailure;
            return Task.FromResult<byte[]?>(ArSoft.Encode(response));
        }
    }

    /// <summary>
    /// Answers A 192.0.2.1; CNAMEs cloaked.* to a blocked tracker; big.* is too large for UDP; rude.* sends its
    /// large answer over UDP anyway.
    /// </summary>
    private sealed class FakeUpstream : IDnsRequestHandler
    {
        private readonly ConcurrentDictionary<string, int> _counts = new();

        public int Count(string name) => _counts.GetValueOrDefault(name);

        public Task<byte[]?> HandleAsync(ReadOnlyMemory<byte> request, DnsRequestContext context, CancellationToken cancellationToken)
        {
            var bytes = request.ToArray();
            var query = ArSoft.Decode(bytes);
            var name = query.Questions[0].Name.ToString().TrimEnd('.');
            _counts.AddOrUpdate(name, 1, (_, n) => n + 1);

            if (name.StartsWith("slow."))
            {
                var slow = query.CreateResponseInstance();
                slow.AnswerRecords.Add(new ARecord(query.Questions[0].Name, 60, IPAddress.Parse("192.0.2.2")));
                return Task.Delay(300, cancellationToken).ContinueWith(_ => (byte[]?)ArSoft.Encode(slow), cancellationToken);
            }

            if (name.StartsWith("cloaked."))
                return Task.FromResult<byte[]?>(ArSoft.CnameResponse(bytes, ["tracker.bad.example"], IPAddress.Parse("192.0.2.66")));

            var response = query.CreateResponseInstance();
            if (name.StartsWith("rude."))
            {
                // Ignores the client's size limit, even over UDP.
                for (var i = 0; i < 40; i++)
                    response.AnswerRecords.Add(new ARecord(query.Questions[0].Name, 60, IPAddress.Parse($"198.51.100.{i + 1}")));
                return Task.FromResult<byte[]?>(ArSoft.Encode(response));
            }

            if (name.StartsWith("big."))
            {
                if (context.Protocol == DnsProtocol.Udp)
                {
                    response.IsTruncated = true;
                    return Task.FromResult<byte[]?>(ArSoft.Encode(response));
                }

                for (var i = 0; i < 40; i++)
                    response.AnswerRecords.Add(new ARecord(query.Questions[0].Name, 60, IPAddress.Parse($"198.51.100.{i + 1}")));
                return Task.FromResult<byte[]?>(ArSoft.Encode(response));
            }

            response.AnswerRecords.Add(new ARecord(query.Questions[0].Name, 60, IPAddress.Parse("192.0.2.1")));
            return Task.FromResult<byte[]?>(ArSoft.Encode(response));
        }
    }
}
