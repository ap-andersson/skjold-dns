using System.Net;
using Skjold.Dns.Filtering;
using Skjold.Dns.Server;
using Skjold.Server.Services;

namespace Skjold.Server.Tests;

public sealed class GroupStatsTests : IAsyncLifetime
{
    private readonly SkjoldFactory _primary = new("primary");
    private readonly SkjoldFactory _replica = new("replica", presetPassword: false);
    private HttpClient _primaryClient = null!;
    private HttpClient _replicaClient = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _primaryClient = _primary.CreateAdminClient();
        _replicaClient = _replica.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await _replica.JoinAsync(_primary, _replicaClient)).StatusCode);

        await Log(_primary, "doubleclick.net", "192.168.1.10", blocked: true);
        await Log(_primary, "example.com", "192.168.1.11", ms: 10);
        await Log(_replica, "example.com", "192.168.1.10", ms: 30);
        await Log(_replica, "example.com", "192.168.1.12", ms: 30);
        await Log(_replica, "nrk.no", "192.168.1.12", ms: 30);
    }

    public ValueTask DisposeAsync()
    {
        _replica.Dispose();
        _primary.Dispose();
        return ValueTask.CompletedTask;
    }

    private static async Task Log(SkjoldFactory instance, string name, string client, bool blocked = false, double ms = 0)
    {
        var writer = instance.Get<QueryLogWriter>();
        writer.Write(new QueryLogEntry(DateTimeOffset.UtcNow, client, DnsProtocol.Udp, name, 1,
            blocked ? QueryStatus.Blocked : QueryStatus.Forwarded, 0, blocked ? FilterSource.Rule : FilterSource.None, 0, null,
            blocked ? null : "1.1.1.1", ms));
        await writer.FlushAsync(Token);
    }

    private static async Task<OverviewStats> Overview(HttpClient client, string? instance = null) =>
        (await client.GetJson<OverviewStats>(instance is null ? "/api/stats/overview" : $"/api/stats/overview?instance={instance}"))!;

    [Fact]
    public async Task By_default_only_this_instance_is_counted()
    {
        var stats = await Overview(_primaryClient);
        Assert.Equal(2, stats.Summary.TotalQueries);
        Assert.Equal(_primary.Get<Data.ConfigStore>().InstanceId, Assert.Single(stats.Sources).Id);
    }

    [Fact]
    public async Task All_adds_up_every_instance()
    {
        var stats = await Overview(_primaryClient, "all");

        Assert.Equal(5, stats.Summary.TotalQueries);
        Assert.Equal(1, stats.Summary.BlockedQueries);
        Assert.Equal(20, stats.Summary.BlockedPercent);
        Assert.Equal(3, stats.Summary.UniqueClients); // .10 asked both instances but is one device
        Assert.Equal(25, stats.Summary.AverageUpstreamMs); // (10 + 30 + 30 + 30) / 4
        Assert.Equal(new TopItem("example.com", 3), stats.TopDomains[0]);
        Assert.Equal([new TopItem("192.168.1.10", 2), new TopItem("192.168.1.12", 2), new TopItem("192.168.1.11", 1)], stats.TopClients);
        Assert.Equal(5, stats.Timeline.Sum(b => b.Total));
        Assert.All(stats.Sources, s => Assert.True(s.Included));
        Assert.Equal(2, stats.Sources.Count);
    }

    [Fact]
    public async Task A_replica_can_show_the_whole_group_and_the_primary_alone()
    {
        Assert.Equal(5, (await Overview(_replicaClient, "all")).Summary.TotalQueries);

        var primaryId = _primary.Get<Data.ConfigStore>().InstanceId;
        var primaryOnly = await Overview(_replicaClient, primaryId.ToString());
        Assert.Equal(2, primaryOnly.Summary.TotalQueries);
        Assert.Equal(primaryId, Assert.Single(primaryOnly.Sources).Id);
    }

    [Fact]
    public async Task An_instance_that_is_down_is_left_out_and_named()
    {
        _replica.Down = true;
        var replicaId = _replica.Get<Data.ConfigStore>().InstanceId;

        var all = await Overview(_primaryClient, "all");
        Assert.Equal(2, all.Summary.TotalQueries);
        var missing = Assert.Single(all.Sources, s => !s.Included);
        Assert.Equal((replicaId, "Can't reach it"), (missing.Id, missing.Error));

        var only = await Overview(_primaryClient, replicaId.ToString());
        Assert.Equal(0, only.Summary.TotalQueries);
        Assert.False(Assert.Single(only.Sources).Included);
    }

    [Fact]
    public async Task Unknown_instances_are_refused()
    {
        var response = await _primaryClient.GetAsync($"/api/stats/overview?instance={Guid.NewGuid()}", Token);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
