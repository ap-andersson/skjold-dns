using System.Net;
using Skjold.Dns.Filtering;
using Skjold.Dns.Server;
using Skjold.Server.Api;
using Skjold.Server.Data;
using Skjold.Server.Services;

namespace Skjold.Server.Tests;

public sealed class PrivacyTests : IDisposable
{
    private readonly SkjoldFactory _primary = new("primary");
    private readonly SkjoldFactory _replica = new("replica", presetPassword: false);
    private readonly HttpClient _client;

    public PrivacyTests() => _client = _primary.CreateAdminClient();

    public void Dispose()
    {
        _replica.Dispose();
        _primary.Dispose();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task Log(SkjoldFactory instance, string name, string client = "192.168.1.20", string? cname = null)
    {
        var writer = instance.Get<QueryLogWriter>();
        writer.Write(new QueryLogEntry(DateTimeOffset.UtcNow, client, DnsProtocol.Udp, name, 1,
            cname is null ? QueryStatus.Forwarded : QueryStatus.Blocked, 0, cname is null ? FilterSource.None : FilterSource.Rule,
            cname is null ? 0 : 7, cname, "1.1.1.1", 3));
        await writer.FlushAsync(Token);
    }

    private static async Task<QueryLogItem[]> Entries(HttpClient client) =>
        (await client.GetJson<QueryLogPage>("/api/querylog"))!.Items.ToArray();

    private async Task SetPrivacy(QueryLogPrivacy privacy)
    {
        var settings = await _client.GetJson<SyncedSettings>("/api/settings");
        var response = await _client.PutJson("/api/settings", settings! with { QueryLogPrivacy = privacy });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task<HttpResponseMessage> Cleanup(HttpClient client, LogCleanupKind kind) =>
        await client.PostJson("/api/querylog/cleanup", new LogCleanupInput(kind));

    [Fact]
    public async Task Hiding_domains_keeps_everything_else()
    {
        await SetPrivacy(QueryLogPrivacy.HideDomains);
        await Log(_primary, "secret.example", cname: "tracker.example");

        var entry = Assert.Single(await Entries(_client));
        Assert.Equal("", entry.Name);
        Assert.Null(entry.BlockedCname);
        Assert.Equal((FilterSource.Rule, 0, null), (entry.BlockSource, entry.BlockSourceId, entry.BlockSourceName));
        Assert.Equal("192.168.1.20", entry.Client);
        Assert.Equal("1.1.1.1", entry.Upstream);

        var summary = await _client.GetJson<StatsSummary>("/api/stats/summary");
        Assert.Equal(1, summary!.TotalQueries);
        Assert.Equal(0, summary.UniqueDomains);
        Assert.Empty((await _client.GetJson<List<TopItem>>("/api/stats/top?kind=BlockedDomains"))!);
        Assert.Single((await _client.GetJson<List<TopItem>>("/api/stats/top?kind=Clients"))!);
    }

    [Fact]
    public async Task Hiding_domains_and_clients()
    {
        await SetPrivacy(QueryLogPrivacy.HideDomainsAndClients);
        await Log(_primary, "secret.example");

        var entry = Assert.Single(await Entries(_client));
        Assert.Equal("", entry.Name);
        Assert.Equal("", entry.Client);
        var summary = await _client.GetJson<StatsSummary>("/api/stats/summary");
        Assert.Equal((1, 0, 0), (summary!.TotalQueries, summary.UniqueDomains, summary.UniqueClients));
        Assert.Empty((await _client.GetJson<List<TopItem>>("/api/stats/top?kind=Clients"))!);
    }

    [Fact]
    public async Task Cleanups_remove_what_was_recorded_before()
    {
        await Log(_primary, "one.example");
        await Log(_primary, "two.example", cname: "tracker.example");

        Assert.Equal(HttpStatusCode.OK, (await Cleanup(_client, LogCleanupKind.RemoveDomains)).StatusCode);
        var entries = await Entries(_client);
        Assert.Equal(2, entries.Length);
        Assert.All(entries, e => Assert.Equal(("", null, 0L, "192.168.1.20"), (e.Name, e.BlockedCname, e.BlockSourceId, e.Client)));

        // The level stays: new entries are recorded in full.
        await Log(_primary, "three.example");
        Assert.Equal("three.example", (await Entries(_client))[0].Name);

        Assert.Equal(HttpStatusCode.OK, (await Cleanup(_client, LogCleanupKind.RemoveDomainsAndClients)).StatusCode);
        Assert.All(await Entries(_client), e => Assert.Equal(("", ""), (e.Name, e.Client)));
        Assert.Equal(3, (await _client.GetJson<StatsSummary>("/api/stats/summary"))!.TotalQueries);

        Assert.Equal(HttpStatusCode.OK, (await Cleanup(_client, LogCleanupKind.ClearAll)).StatusCode);
        Assert.Empty(await Entries(_client));
    }

    [Fact]
    public async Task Cleanups_reach_every_instance_also_ones_that_were_down()
    {
        // Cleanups from before joining are not for the new instance's log.
        await Cleanup(_client, LogCleanupKind.ClearAll);
        await Log(_replica, "before-joining.example");
        var replicaClient = _replica.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await _replica.JoinAsync(_primary, replicaClient)).StatusCode);
        Assert.Single(await Entries(replicaClient));

        // Asked for on the replica: both logs are cleaned.
        await Log(_primary, "primary.example");
        Assert.Equal(HttpStatusCode.OK, (await Cleanup(replicaClient, LogCleanupKind.RemoveDomains)).StatusCode);
        Assert.Equal("", Assert.Single(await Entries(_client)).Name);
        Assert.Equal("", Assert.Single(await Entries(replicaClient)).Name);

        // The replica is down while the log is cleared; it clears its own when it's back.
        await Log(_replica, "while-up.example");
        _primary.Down = true; // the replica can't reach it, and its live stream is cut
        _replica.Get<Sync.SyncService>().Restart();
        for (var i = 0; i < 100 && _replica.Get<Sync.SyncService>().Status.Connected; i++)
            await Task.Delay(50, Token);
        Assert.Equal(HttpStatusCode.OK, (await Cleanup(_client, LogCleanupKind.ClearAll)).StatusCode);
        Assert.Empty(await Entries(_client));
        Assert.Equal(2, (await Entries(replicaClient)).Length);
        _primary.Down = false;
        for (var i = 0; i < 100 && (await Entries(replicaClient)).Length > 0; i++)
            await Task.Delay(100, Token);
        Assert.Empty(await Entries(replicaClient));
    }

    [Fact]
    public async Task The_level_is_shared_by_the_group()
    {
        var replicaClient = _replica.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await _replica.JoinAsync(_primary, replicaClient)).StatusCode);
        await SetPrivacy(QueryLogPrivacy.HideDomainsAndClients);
        await Log(_replica, "x.example");
        Assert.Equal(("", ""), (Assert.Single(await Entries(replicaClient)).Name, Assert.Single(await Entries(replicaClient)).Client));
    }
}
