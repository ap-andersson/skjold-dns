using Microsoft.Extensions.Time.Testing;
using Skjold.Dns.Filtering;
using Skjold.Dns.Protocol;
using Skjold.Dns.Server;
using Skjold.Dns.Upstream;

namespace Skjold.Dns.Tests;

public sealed class RateLimitTests
{
    private readonly FakeTimeProvider _time = new();

    [Fact]
    public void A_burst_up_to_the_limit_passes_then_the_rest_is_refused_until_it_refills()
    {
        var limiter = new ClientRateLimiter(_time);
        for (var i = 0; i < 10; i++)
            Assert.Equal(RateLimitResult.Allowed, limiter.Check("10.0.0.2", 10));
        Assert.Equal(RateLimitResult.RefusedAndReport, limiter.Check("10.0.0.2", 10));
        Assert.Equal(RateLimitResult.Refused, limiter.Check("10.0.0.2", 10));

        // Other clients have their own allowance.
        Assert.Equal(RateLimitResult.Allowed, limiter.Check("10.0.0.3", 10));

        // A tenth of a second refills one query at 10 per second.
        _time.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Equal(RateLimitResult.Allowed, limiter.Check("10.0.0.2", 10));
        Assert.Equal(RateLimitResult.Refused, limiter.Check("10.0.0.2", 10));
    }

    [Fact]
    public void Refusals_are_reported_at_most_once_a_minute_per_client()
    {
        var limiter = new ClientRateLimiter(_time);
        Assert.Equal(RateLimitResult.Allowed, limiter.Check("c", 1));
        Assert.Equal(RateLimitResult.RefusedAndReport, limiter.Check("c", 1));

        _time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(RateLimitResult.Allowed, limiter.Check("c", 1));
        Assert.Equal(RateLimitResult.Refused, limiter.Check("c", 1));

        _time.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(RateLimitResult.Allowed, limiter.Check("c", 1));
        Assert.Equal(RateLimitResult.RefusedAndReport, limiter.Check("c", 1));
    }

    [Fact]
    public void Zero_means_no_limit_and_idle_clients_are_forgotten()
    {
        var limiter = new ClientRateLimiter(_time);
        for (var i = 0; i < 10_000; i++)
            Assert.Equal(RateLimitResult.Allowed, limiter.Check("c", 0));
        Assert.Equal(0, limiter.Count);

        limiter.Check("a", 5);
        limiter.Check("b", 5);
        Assert.Equal(2, limiter.Count);
        _time.Advance(TimeSpan.FromMinutes(2));
        limiter.Check("b", 5);
        Assert.Equal(1, limiter.Count);
    }

    [Fact]
    public async Task Queries_over_the_limit_get_refused_and_one_log_entry()
    {
        var filter = new FilterEngine();
        filter.Swap(new FilterSnapshot([CompiledList.FromParseResult(1, ListType.Block, ListParser.Parse("ads.example.com"))], []));
        var log = new Log();
        var settings = new StaticDnsSettingsProvider(new DnsSettings { RateLimitPerSecond = 3 });
        var processor = new QueryProcessor(filter, settings, new UpstreamForwarder(), log, time: _time);
        var context = new DnsRequestContext("192.168.1.50", DnsProtocol.Udp);

        var rcodes = new List<DnsRCode>();
        for (var i = 0; i < 6; i++)
        {
            var response = await processor.HandleAsync(ArSoft.Query("ads.example.com"), context, TestContext.Current.CancellationToken);
            rcodes.Add(DnsHeader.Read(response!).RCode);
        }

        Assert.Equal([DnsRCode.NoError, DnsRCode.NoError, DnsRCode.NoError, DnsRCode.Refused, DnsRCode.Refused, DnsRCode.Refused], rcodes);
        Assert.Equal(3, log.Entries.Count(e => e.Status == QueryStatus.Blocked));
        var limited = Assert.Single(log.Entries, e => e.Status == QueryStatus.RateLimited);
        Assert.Equal(("ads.example.com", "192.168.1.50"), (limited.Name, limited.Client));

        // Turning the limit off lets everything through again.
        settings.Current = settings.Current with { RateLimitPerSecond = 0 };
        var after = await processor.HandleAsync(ArSoft.Query("ads.example.com"), context, TestContext.Current.CancellationToken);
        Assert.Equal(DnsRCode.NoError, DnsHeader.Read(after!).RCode);
    }

    [Fact]
    public void At_most_the_given_number_of_queries_per_client_wait_at_once()
    {
        var limiter = new ClientRateLimiter(_time);
        for (var i = 0; i < 256; i++)
            Assert.Equal(RateLimitResult.Allowed, limiter.TryStartWaiting("tv", 256));
        Assert.Equal(RateLimitResult.RefusedAndReport, limiter.TryStartWaiting("tv", 256));
        Assert.Equal(RateLimitResult.Refused, limiter.TryStartWaiting("tv", 256));
        Assert.Equal(RateLimitResult.Allowed, limiter.TryStartWaiting("phone", 256));

        limiter.StopWaiting("tv");
        Assert.Equal(RateLimitResult.Allowed, limiter.TryStartWaiting("tv", 256));
        for (var i = 0; i < 256; i++)
            limiter.StopWaiting("tv");
        Assert.Equal(0, limiter.Waiting("tv"));
    }

    [Fact]
    public async Task A_client_with_256_queries_waiting_for_a_silent_upstream_gets_refused_and_others_still_get_through()
    {
        var upstream = new SilentUpstream();
        var settings = new DnsSettings(); // 1024 in flight, so 256 per client
        Assert.Equal(256, settings.MaxWaitingPerClient);
        var processor = new QueryProcessor(new FilterEngine(), new StaticDnsSettingsProvider(settings), upstream, new Log(), time: _time);
        var tv = new DnsRequestContext("192.168.1.60", DnsProtocol.Udp);
        var token = TestContext.Current.CancellationToken;

        var waiting = Enumerable.Range(0, settings.MaxWaitingPerClient)
            .Select(i => processor.HandleAsync(ArSoft.Query($"q{i}.example.com"), tv, token))
            .ToList();
        Assert.All(waiting, t => Assert.False(t.IsCompleted));

        var refused = await processor.HandleAsync(ArSoft.Query("one-more.example.com"), tv, token);
        Assert.Equal(DnsRCode.Refused, DnsHeader.Read(refused!).RCode);

        var phone = processor.HandleAsync(ArSoft.Query("phone.example.com"), new DnsRequestContext("192.168.1.61", DnsProtocol.Udp), token);
        Assert.False(phone.IsCompleted); // waiting for the upstream like everyone else, not refused

        upstream.GiveUp();
        await Task.WhenAll(waiting.Append(phone));
        var again = await processor.HandleAsync(ArSoft.Query("after.example.com"), tv, token);
        Assert.Equal(DnsRCode.ServFail, DnsHeader.Read(again!).RCode); // allowed to wait again; the upstream still fails
    }

    /// <summary>An upstream that doesn't answer until told to give up, like one that times out.</summary>
    private sealed class SilentUpstream : IUpstreamForwarder
    {
        private TaskCompletionSource<UpstreamResponse?> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void GiveUp()
        {
            var answer = _answer;
            _answer = new TaskCompletionSource<UpstreamResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _answer.SetResult(null);
            answer.SetResult(null);
        }

        public Task<UpstreamResponse?> ForwardAsync(ReadOnlyMemory<byte> query, DnsQuery parsed, IReadOnlyList<UpstreamServer> servers,
            bool clientUsesTcp, TimeSpan timeout, CancellationToken cancellationToken) => _answer.Task;
    }

    private sealed class Log : IQueryLogSink
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<QueryLogEntry> _entries = new();
        public IReadOnlyList<QueryLogEntry> Entries => _entries.ToArray();
        public void Write(QueryLogEntry entry) => _entries.Enqueue(entry);
    }
}
