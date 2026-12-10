using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Skjold.Dns.Server;
using Skjold.Dns.Upstream;
using Skjold.Server.Api;
using Skjold.Server.Data;
using Skjold.Server.Services;

namespace Skjold.Server.Tests;

public sealed class EventLogTests : IDisposable
{
    private readonly SkjoldFactory _factory = new("events");
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-10T12:00:00Z"));

    public void Dispose() => _factory.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>A second event log on the instance's database, on a fake clock.</summary>
    private async Task<EventLog> StartFakeClockLogAsync()
    {
        _ = _factory.Server; // starts the instance (database, config)
        var log = new EventLog(_factory.Get<Database>(), _factory.Get<ConfigStore>(), _time, NullLogger<EventLog>.Instance);
        await log.StartAsync(Token);
        return log;
    }

    [Fact]
    public async Task An_ongoing_problem_is_one_entry_with_a_count_and_an_end()
    {
        var log = await StartFakeClockLogAsync();
        for (var i = 0; i < 5; i++)
        {
            log.Ongoing("test:problem", EventLevel.Warning, "Test", $"Broken, try {i + 1}");
            _time.Advance(TimeSpan.FromSeconds(10));
        }

        await log.FlushAsync(Token);
        var open = Assert.Single(await log.OngoingAsync(EventLevel.Info, Token));
        Assert.Equal((5, "Broken, try 5", true), (open.Count, open.Message, open.Ongoing));

        log.Ended("test:problem", "Fixed");
        await log.FlushAsync(Token);
        Assert.Empty(await log.OngoingAsync(EventLevel.Info, Token));
        var entry = (await log.ListAsync(EventLevel.Warning, null, 10, Token)).Single(e => e.Category == "Test");
        Assert.Equal(("Fixed", false, 5), (entry.Message, entry.Ongoing, entry.Count));
        Assert.Equal(_time.GetUtcNow(), entry.EndedAt);
        Assert.Equal(TimeSpan.FromSeconds(50), entry.EndedAt - entry.StartedAt);
        await log.StopAsync(Token);
    }

    [Fact]
    public async Task A_problem_that_goes_quiet_ends_by_itself_and_a_new_one_starts_fresh()
    {
        var log = await StartFakeClockLogAsync();
        log.Ongoing("test:quiet", EventLevel.Warning, "Test", "Busy", TimeSpan.FromMinutes(5));
        _time.Advance(TimeSpan.FromMinutes(4));
        log.Sweep();
        Assert.True(log.IsOngoing("test:quiet"));

        _time.Advance(TimeSpan.FromMinutes(5));
        log.Sweep();
        Assert.False(log.IsOngoing("test:quiet"));

        log.Ongoing("test:quiet", EventLevel.Warning, "Test", "Busy again", TimeSpan.FromMinutes(5));
        await log.FlushAsync(Token);
        var entries = (await log.ListAsync(EventLevel.Info, null, 10, Token)).Where(e => e.Category == "Test").ToList();
        Assert.Equal(["Busy again", "Busy"], entries.Select(e => e.Message));
        Assert.Equal(_time.GetUtcNow() - TimeSpan.FromMinutes(9), entries[1].StartedAt);
        Assert.Equal(entries[1].StartedAt, entries[1].EndedAt); // ended when it was last seen
        await log.StopAsync(Token);
    }

    [Fact]
    public async Task Problems_left_open_by_the_last_run_are_closed_at_start()
    {
        var first = await StartFakeClockLogAsync();
        first.Ongoing("test:left-open", EventLevel.Error, "Test", "Was going on");
        await first.FlushAsync(Token);
        await first.StopAsync(Token); // saves it as it stands, still open

        var second = new EventLog(_factory.Get<Database>(), _factory.Get<ConfigStore>(), _time, NullLogger<EventLog>.Instance);
        await second.StartAsync(Token);
        await Task.Delay(200, Token);
        Assert.DoesNotContain(await second.OngoingAsync(EventLevel.Info, Token), e => e.Category == "Test");
        await second.StopAsync(Token);
    }

    [Fact]
    public async Task Changes_made_through_the_api_are_logged_in_words()
    {
        using var client = _factory.CreateAdminClient();
        var settings = await client.GetJson<SyncedSettings>("/api/settings");
        (await client.PutJson("/api/settings", settings! with { RateLimitPerSecond = 500, CacheSize = 2000 })).EnsureSuccessStatusCode();
        (await client.PostJson("/api/blocking", new { enabled = false, durationSeconds = 300 })).EnsureSuccessStatusCode();
        (await client.PostJson("/api/auth/keys", new { name = "widget", access = "Read" })).EnsureSuccessStatusCode();

        await _factory.Get<EventLog>().FlushAsync(Token);
        var log = await client.GetJson<EventsResponse>("/api/events");
        var messages = log!.Items.Select(e => e.Message).ToList();
        Assert.Contains("Settings changed: cache size, rate limit per second.", messages);
        Assert.Contains("Blocking paused for 5 minutes on every instance.", messages);
        Assert.Contains("API key \"widget\" created (read only).", messages);
        Assert.Contains(messages, m => m.StartsWith("SkjoldDNS ") && m.EndsWith(" started."));
    }

    [Fact]
    public async Task Upstreams_down_are_a_warning_and_all_of_them_an_error_until_one_is_back()
    {
        _ = _factory.Server;
        var a = new UpstreamServer(new IPEndPoint(IPAddress.Parse("192.0.2.1"), 53));
        var b = new UpstreamServer(new IPEndPoint(IPAddress.Parse("192.0.2.2"), 53));
        var log = _factory.Get<EventLog>();
        var reporter = new DnsEventReporter(log, new StaticDnsSettingsProvider(new DnsSettings { Upstreams = [a, b] }));

        reporter.UpstreamDown(a, "no answer", 2);
        await log.FlushAsync(Token);
        var ongoing = await log.OngoingAsync(EventLevel.Warning, Token);
        Assert.Equal(EventLevel.Warning, Assert.Single(ongoing).Level);

        reporter.UpstreamDown(b, "no answer", 2);
        await log.FlushAsync(Token);
        var all = Assert.Single(await log.OngoingAsync(EventLevel.Warning, Token)); // the error replaces the warning
        Assert.StartsWith("None of the upstreams answers", all.Message);

        reporter.UpstreamBack(b);
        reporter.UpstreamDown(a, "no answer", 3); // still failing, while b answers again
        await log.FlushAsync(Token);
        ongoing = await log.OngoingAsync(EventLevel.Warning, Token);
        Assert.Equal("upstream 192.0.2.1", Assert.Single(ongoing).Message[4..22]);
    }

    [Fact]
    public async Task Unexpected_errors_from_the_framework_are_caught_but_not_skjolds_own()
    {
        _ = _factory.Server;
        var loggers = _factory.Get<ILoggerFactory>();
        loggers.CreateLogger("Microsoft.Example").LogError(new InvalidOperationException("boom"), "Request failed");
        loggers.CreateLogger("Skjold.Server.Example").LogError("Reported in words elsewhere");

        var log = _factory.Get<EventLog>();
        await log.FlushAsync(Token);
        var errors = await log.ListAsync(EventLevel.Error, null, 10, Token);
        var caught = Assert.Single(errors);
        Assert.Contains("Request failed (InvalidOperationException: boom)", caught.Message);
    }

    [Fact]
    public async Task All_instances_shows_both_sides_of_a_join()
    {
        using var replica = new SkjoldFactory("events-replica", presetPassword: false);
        (await replica.JoinAsync(_factory)).EnsureSuccessStatusCode();
        await replica.Get<EventLog>().FlushAsync(Token);
        await _factory.Get<EventLog>().FlushAsync(Token);

        using var client = _factory.CreateAdminClient();
        var all = await client.GetJson<EventsResponse>("/api/events?instance=all");
        Assert.Equal(2, all!.Sources.Count(s => s.Included));
        Assert.Contains(all.Items, e => e.InstanceName == "events" && e.Message.StartsWith("events-replica joined the group"));
        Assert.Contains(all.Items, e => e.InstanceName == "events-replica" && e.Message.StartsWith("Joined the group of events"));
        Assert.True(all.Items.Zip(all.Items.Skip(1)).All(p => p.First.StartedAt >= p.Second.StartedAt), "newest first");
    }

    [Fact]
    public void Settings_changes_are_named_in_words() =>
        Assert.Equal(["keep private questions local", "rate limit per second"],
            SettingsChanges.Describe(new SyncedSettings(), new SyncedSettings { RateLimitPerSecond = 5, KeepPrivateQuestionsLocal = false }));
}
