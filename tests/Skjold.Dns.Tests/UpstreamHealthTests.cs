using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Time.Testing;
using Skjold.Dns.Protocol;
using Skjold.Dns.Server;
using Skjold.Dns.Upstream;

namespace Skjold.Dns.Tests;

public sealed class UpstreamHealthTests
{
    private static readonly UpstreamServer A = new(new IPEndPoint(IPAddress.Parse("192.0.2.1"), 53));
    private static readonly UpstreamServer B = new(new IPEndPoint(IPAddress.Parse("192.0.2.2"), 53));
    private static readonly UpstreamServer C = new(new IPEndPoint(IPAddress.Parse("192.0.2.3"), 53));

    private readonly FakeTimeProvider _time = new();

    [Fact]
    public void The_faster_upstream_gets_more_queries_but_not_all()
    {
        var health = new UpstreamHealth(_time);
        health.Answered(A, TimeSpan.FromMilliseconds(10));
        health.Answered(B, TimeSpan.FromMilliseconds(20));

        var firstA = Enumerable.Range(0, 3000).Count(_ => health.Order([A, B])[0] == A);
        Assert.InRange(firstA, 1700, 2300); // twice as fast → about two thirds
    }

    [Fact]
    public void Unmeasured_upstreams_get_tried_too()
    {
        var health = new UpstreamHealth(_time);
        health.Answered(A, TimeSpan.FromMilliseconds(10));
        Assert.Contains(Enumerable.Range(0, 200).Select(_ => health.Order([A, B])[0]), s => s == B);
    }

    [Fact]
    public void A_failed_upstream_is_skipped_then_retried_by_one_query_with_doubling_pauses()
    {
        var health = new UpstreamHealth(_time);
        health.Failed(A, "no answer");
        Assert.Equal([B, A], health.Order([A, B])); // last resort only

        _time.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal([A, B], health.Order([A, B])); // one query retries it
        Assert.Equal([B, A], health.Order([A, B])); // the others don't

        health.Failed(A, "no answer"); // still down: now 60 s
        _time.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal([B, A], health.Order([A, B]));
        _time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(A, health.Order([A, B])[0]);

        health.Answered(A, TimeSpan.FromMilliseconds(5));
        Assert.Equal(UpstreamState.Up, health.Status([A])[0].State);
    }

    [Fact]
    public void When_all_are_down_they_are_all_tried_soonest_back_first_and_a_single_upstream_always_is()
    {
        var health = new UpstreamHealth(_time);
        health.Failed(A, "no answer");
        health.Failed(A, "no answer"); // 60 s
        health.Failed(B, "no answer"); // 30 s
        Assert.Equal([B, A], health.Order([A, B]));

        health.Failed(C, "no answer");
        Assert.Equal([C], health.Order([C]));
    }

    [Fact]
    public void Status_reports_each_upstream()
    {
        var health = new UpstreamHealth(_time);
        health.Answered(A, TimeSpan.FromMilliseconds(10));
        health.Answered(A, TimeSpan.FromMilliseconds(20)); // 10 + 0.3 × 10
        health.Failed(B, "connection refused");

        var status = health.Status([A, B, C]);
        Assert.Equal(("192.0.2.1", UpstreamState.Up, 13.0, 2L), (status[0].Server, status[0].State, status[0].AverageMs, status[0].Answered));
        Assert.Equal((UpstreamState.Down, "connection refused"), (status[1].State, status[1].LastError));
        Assert.Equal(_time.GetUtcNow() + UpstreamHealth.FirstPause, status[1].DownUntil);
        Assert.Equal(UpstreamState.Unknown, status[2].State);
    }

    [Fact]
    public void An_upstream_is_reported_after_failing_twice_in_a_row_and_when_it_is_back()
    {
        var events = new RecordingEvents();
        var health = new UpstreamHealth(_time, events: events);

        health.Failed(A, "no answer"); // one lost packet: not worth telling anyone
        Assert.Empty(events.Seen);
        health.Answered(A, TimeSpan.FromMilliseconds(5));
        health.Failed(A, "no answer");
        Assert.Empty(events.Seen);
        health.Failed(A, "no answer");
        Assert.Equal(["down 192.0.2.1 2"], events.Seen);

        health.Answered(A, TimeSpan.FromMilliseconds(5));
        Assert.Equal(["down 192.0.2.1 2", "back 192.0.2.1"], events.Seen);
    }

    [Fact]
    public void A_question_that_times_out_while_others_are_answered_is_a_slow_name_not_a_down_upstream()
    {
        var events = new RecordingEvents();
        var health = new UpstreamHealth(_time, events: events);
        health.Answered(A, TimeSpan.FromMilliseconds(5));
        _time.Advance(TimeSpan.FromSeconds(1));
        health.Answered(A, TimeSpan.FromMilliseconds(5)); // while the slow one waited
        _time.Advance(TimeSpan.FromSeconds(1));

        for (var i = 0; i < 3; i++)
            health.Failed(A, "no answer within 2000 ms", waited: TimeSpan.FromSeconds(2));

        var status = health.Status([A]).Single();
        Assert.Equal((UpstreamState.Up, 3L), (status.State, status.Failed));
        Assert.Empty(events.Seen);

        // Nothing at all for the whole wait: that's down.
        _time.Advance(TimeSpan.FromSeconds(5));
        health.Failed(A, "no answer within 2000 ms", waited: TimeSpan.FromSeconds(2));
        Assert.Equal(UpstreamState.Down, health.Status([A]).Single().State);
    }

    private sealed class RecordingEvents : IDnsEvents
    {
        public List<string> Seen { get; } = [];
        public void UpstreamDown(UpstreamServer server, string reason, int failuresInARow) => Seen.Add($"down {server} {failuresInARow}");
        public void UpstreamBack(UpstreamServer server) => Seen.Add($"back {server}");
        public void ClientRateLimited(string client, string reason) => Seen.Add($"limited {client}");
        public void ListenerFull() => Seen.Add("full");
    }

    [Fact]
    public async Task A_silent_upstream_costs_one_timeout_then_is_skipped()
    {
        await using var working = new DnsListener(new Answerer(), new DnsListenerOptions { Address = IPAddress.Loopback, Port = 0 });
        working.Start();
        using var silent = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); // receives, never answers
        silent.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        var dead = new UpstreamServer((IPEndPoint)silent.LocalEndPoint!);
        var alive = new UpstreamServer(working.UdpEndPoint!);
        var health = new UpstreamHealth();
        health.Answered(dead, TimeSpan.FromMilliseconds(0.1)); // looks fastest, so it's asked first
        var forwarder = new UpstreamForwarder(health: health);
        var timeout = TimeSpan.FromMilliseconds(300);

        async Task<TimeSpan> Ask()
        {
            var query = ArSoft.Query("www.example.com");
            var started = Stopwatch.GetTimestamp();
            var response = await forwarder.ForwardAsync(query, DnsQuery.Parse(query), [dead, alive], false, timeout,
                TestContext.Current.CancellationToken);
            Assert.NotNull(response);
            Assert.Equal(alive, response.Server);
            return Stopwatch.GetElapsedTime(started);
        }

        // Make sure the dead one is asked first once (it's picked at random, weighted by speed).
        TimeSpan first;
        do first = await Ask(); while (first < timeout && health.Status([dead])[0].State != UpstreamState.Down);
        Assert.Equal(UpstreamState.Down, health.Status([dead])[0].State);

        for (var i = 0; i < 5; i++)
            Assert.True(await Ask() < timeout, "the silent upstream should be skipped now");
    }

    private sealed class Answerer : IDnsRequestHandler
    {
        public Task<byte[]?> HandleAsync(ReadOnlyMemory<byte> request, DnsRequestContext context, CancellationToken cancellationToken)
        {
            var parsed = DnsQuery.Parse(request.Span);
            return Task.FromResult<byte[]?>(DnsResponseBuilder.NullAddress(request.Span, parsed, 60));
        }
    }
}
