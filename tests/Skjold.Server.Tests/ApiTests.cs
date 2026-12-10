using System.Net;
using System.Net.Sockets;
using Skjold.Dns.Filtering;
using Skjold.Dns.Protocol;
using Skjold.Dns.Server;
using Skjold.Server.Api;
using Skjold.Server.Data;
using Skjold.Server.Services;

namespace Skjold.Server.Tests;

public sealed class ApiTests : IDisposable
{
    private readonly SkjoldFactory _factory = new();
    private readonly HttpClient _client;

    public ApiTests() => _client = _factory.CreateAdminClient();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Status_reports_instance_and_dns()
    {
        var status = await _client.GetJson<StatusResponse>("/api/status");
        Assert.NotNull(status);
        Assert.Equal("test", status.Instance.Name);
        Assert.Equal(InstanceRole.Primary, status.Instance.Role);
        Assert.True(status.Dns.Listening);
        Assert.True(status.Blocking.Active);
    }

    [Fact]
    public async Task Questions_handled_at_once_is_a_per_instance_choice_that_reaches_dns()
    {
        var instance = await _client.GetJson<InstanceResponse>("/api/instance");
        Assert.Equal(1024, instance!.MaxConcurrentQueries);

        var saved = await (await _client.PutJson("/api/instance", new InstanceInput(instance.Name, null, 7, 2048))).Read<InstanceResponse>();
        Assert.Equal(2048, saved!.MaxConcurrentQueries);
        Assert.Equal(512, _factory.Get<Skjold.Dns.Server.IDnsSettingsProvider>().Current.MaxWaitingPerClient);

        // Left out: unchanged. Not one of the choices: refused.
        Assert.Equal(2048, (await (await _client.PutJson("/api/instance", new InstanceInput("renamed", null))).Read<InstanceResponse>())!.MaxConcurrentQueries);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PutJson("/api/instance", new InstanceInput("renamed", null, 7, 3000))).StatusCode);
    }

    [Fact]
    public async Task Rule_blocks_dns_query_immediately_and_is_logged()
    {
        var response = await _client.PostJson("/api/rules", new RuleInput(ListType.Block, RuleMatch.Exact, "*.Ads.Example.com"));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var rule = await response.Read<Rule>();
        Assert.Equal(RuleMatch.Wildcard, rule!.Match);
        Assert.Equal("ads.example.com", rule.Value);

        var answer = await QueryDns("tracker.ads.example.com");
        Assert.Equal(DnsRCode.NoError, DnsHeader.Read(answer).RCode);
        Assert.Equal([0, 0, 0, 0], answer[^4..]);

        await _factory.Get<QueryLogWriter>().FlushAsync(TestContext.Current.CancellationToken);
        var log = await _client.GetJson<QueryLogPage>("/api/querylog?status=Blocked");
        var entry = Assert.Single(log!.Items);
        Assert.Equal("tracker.ads.example.com", entry.Name);
        Assert.Equal(FilterSource.Rule, entry.BlockSource);
        Assert.Equal("ads.example.com", entry.BlockSourceName);

        var summary = await _client.GetJson<StatsSummary>("/api/stats/summary");
        Assert.Equal(1, summary!.BlockedQueries);
        var overview = await _client.GetJson<OverviewStats>("/api/stats/overview?hours=1");
        Assert.Equal("tracker.ads.example.com", Assert.Single(overview!.TopBlocked).Name);
        Assert.Equal(1, overview.Timeline.Sum(b => b.Blocked));
    }

    [Fact]
    public async Task Rules_can_be_updated_and_deleted()
    {
        var created = await (await _client.PostJson("/api/rules", new RuleInput(ListType.Block, RuleMatch.Exact, "a.example.com"))).Read<Rule>();
        var updated = await (await _client.PutJson($"/api/rules/{created!.Id}", new RuleInput(ListType.Allow, RuleMatch.Exact, "b.example.com", Comment: "hi"))).Read<Rule>();
        Assert.Equal(ListType.Allow, updated!.Type);
        Assert.Equal("hi", updated.Comment);

        var duplicate = await _client.PostJson("/api/rules", new RuleInput(ListType.Allow, RuleMatch.Exact, "b.example.com"));
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/rules/{created.Id}", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Empty((await _client.GetJson<List<Rule>>("/api/rules"))!);
    }

    [Theory]
    [InlineData(RuleMatch.Exact, "not a domain")]
    [InlineData(RuleMatch.Regex, "(?<=x)y")]
    [InlineData(RuleMatch.Regex, "")]
    public async Task Invalid_rules_are_rejected(RuleMatch match, string value)
    {
        var response = await _client.PostJson("/api/rules", new RuleInput(ListType.Block, match, value));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Adlist_download_blocks_domains_and_uses_conditional_requests()
    {
        const string url = "https://lists.test/hosts.txt";
        _factory.Lists.Content[url] = "0.0.0.0 ads.example.net\n0.0.0.0 tracker.example.net\n||wild.example.org^\nnot valid line";

        var created = await (await _client.PostJson("/api/adlists", new AdlistInput(url, "Test list"))).Read<AdlistResponse>();
        Assert.NotNull(created);
        (await _client.PostAsync($"/api/adlists/update?wait=true", null, TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();

        var adlist = await _client.GetJson<AdlistResponse>($"/api/adlists/{created.Id}");
        Assert.Equal(AdlistUpdateStatus.Ok, adlist!.State!.Status);
        Assert.Equal(3, adlist.State.Entries);
        Assert.Equal(1, adlist.State.InvalidLines);

        var check = await _client.GetJson<CheckResponse>("/api/check?domain=x.wild.example.org");
        Assert.Equal(FilterAction.Blocked, check!.Decision);
        Assert.Equal("Test list", Assert.Single(check.Matches).SourceName);

        (await _client.PostAsync($"/api/adlists/update?wait=true&id={created.Id}", null, TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();
        adlist = await _client.GetJson<AdlistResponse>($"/api/adlists/{created.Id}");
        Assert.Equal(AdlistUpdateStatus.NotModified, adlist!.State!.Status);

        // Disabling the list takes effect right away.
        await _client.PutJson($"/api/adlists/{created.Id}", new AdlistInput(url, "Test list", Enabled: false));
        check = await _client.GetJson<CheckResponse>("/api/check?domain=ads.example.net");
        Assert.Equal(FilterAction.None, check!.Decision);
    }

    [Fact]
    public async Task Failed_download_keeps_error_state()
    {
        var created = await (await _client.PostJson("/api/adlists", new AdlistInput("https://lists.test/missing", null))).Read<AdlistResponse>();
        await _client.PostAsync("/api/adlists/update?wait=true", null, TestContext.Current.CancellationToken);
        var adlist = await _client.GetJson<AdlistResponse>($"/api/adlists/{created!.Id}");
        Assert.Equal(AdlistUpdateStatus.Error, adlist!.State!.Status);
        Assert.Contains("404", adlist.State.Message);
    }

    [Fact]
    public async Task Adlist_validation()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostJson("/api/adlists", new AdlistInput("ftp://x/y", null))).StatusCode);
        await _client.PostJson("/api/adlists", new AdlistInput("https://a.test/list", null));
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostJson("/api/adlists", new AdlistInput("https://a.test/list", null))).StatusCode);
    }

    [Fact]
    public async Task Settings_validation_and_update()
    {
        var settings = await _client.GetJson<SyncedSettings>("/api/settings");
        var bad = await _client.PutJson("/api/settings", settings! with { Upstreams = ["not-an-ip"] });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        var good = await _client.PutJson("/api/settings", settings with { Upstreams = ["192.0.2.53", "[2001:db8::53]:5353"], BlockingMode = BlockingMode.NxDomain });
        good.EnsureSuccessStatusCode();
        var saved = await _client.GetJson<SyncedSettings>("/api/settings");
        Assert.Equal(BlockingMode.NxDomain, saved!.BlockingMode);
        Assert.Equal(["192.0.2.53", "[2001:db8::53]:5353"], saved.Upstreams);
    }

    [Fact]
    public async Task Blocking_can_be_paused()
    {
        var response = await _client.PostJson("/api/blocking", new BlockingRequest(false, 300));
        var status = await response.Read<BlockingStatus>();
        Assert.False(status!.Active);
        Assert.NotNull(status.DisabledUntil);

        await _client.PostJson("/api/rules", new RuleInput(ListType.Block, RuleMatch.Exact, "paused.example.com"));
        var check = await _client.GetJson<CheckResponse>("/api/check?domain=paused.example.com");
        Assert.False(check!.BlockingActive);

        status = await (await _client.PostJson("/api/blocking", new BlockingRequest(true, null))).Read<BlockingStatus>();
        Assert.True(status!.Active);
    }

    [Fact]
    public async Task Openapi_document_is_served()
    {
        var doc = await _client.GetStringAsync("/openapi/v1.json", TestContext.Current.CancellationToken);
        Assert.Contains("/api/rules", doc);
    }

    [Fact]
    public async Task Unknown_api_route_is_404()
    {
        var response = await _client.GetAsync("/api/nope", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Local_record_is_answered_by_dns_and_validated()
    {
        var response = await _client.PostJson("/api/local-records", new LocalRecordInput("NAS.Home.Example.", "10.0.0.5", Comment: "the nas"));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var record = await response.Read<LocalDnsRecord>();
        Assert.Equal("nas.home.example", record!.Name);
        Assert.Equal("A", record.Type);

        var answer = await QueryDns("nas.home.example");
        Assert.Equal(DnsRCode.NoError, DnsHeader.Read(answer).RCode);
        Assert.Equal([10, 0, 0, 5], answer[^4..]);

        var single = await _client.PostJson("/api/local-records", new LocalRecordInput("unifi", "2001:db8::11"));
        Assert.Equal("AAAA", (await single.Read<LocalDnsRecord>())!.Type);

        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostJson("/api/local-records", new LocalRecordInput("nas.home.example", "10.0.0.5"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostJson("/api/local-records", new LocalRecordInput("nas.home.example", "10.0.0"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostJson("/api/local-records", new LocalRecordInput("bad name", "10.0.0.1"))).StatusCode);

        var disabled = await _client.PutJson($"/api/local-records/{record.Id}", new LocalRecordInput("nas.home.example", "10.0.0.5", Enabled: false));
        Assert.False((await disabled.Read<LocalDnsRecord>())!.Enabled);
        Assert.Equal(1, (await _client.GetJson<StatusResponse>("/api/status"))!.LocalRecords);

        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/local-records/{record.Id}", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Single((await _client.GetJson<List<LocalDnsRecord>>("/api/local-records"))!);
    }

    [Fact]
    public async Task Cache_settings_are_validated_and_cache_can_be_cleared()
    {
        var settings = await _client.GetJson<SyncedSettings>("/api/settings");
        Assert.True(settings!.CacheEnabled);
        Assert.Equal(0, settings.CacheMinTtl);

        var invalid = await _client.PutJson("/api/settings", settings with { CacheMinTtl = 900, CacheMaxTtl = 600 });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        var updated = await _client.PutJson("/api/settings", settings with { CacheMinTtl = 300 });
        Assert.Equal(300, (await updated.Read<SyncedSettings>())!.CacheMinTtl);

        var cache = await _client.GetJson<CacheStatus>("/api/cache");
        Assert.True(cache!.Enabled);
        var cleared = await _client.DeleteAsync("/api/cache", TestContext.Current.CancellationToken);
        Assert.Equal(0, (await cleared.Read<CacheStatus>())!.Entries);
    }

    private async Task<byte[]> QueryDns(string name)
    {
        var query = new List<byte> { 0x12, 0x34, 0x01, 0x00, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (var label in name.Split('.'))
        {
            query.Add((byte)label.Length);
            query.AddRange(label.Select(c => (byte)c));
        }

        query.AddRange([0, 0, 1, 0, 1]);
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Connect(_factory.DnsEndPoint);
        await udp.SendAsync(query.ToArray(), TestContext.Current.CancellationToken);
        var result = await udp.ReceiveAsync(TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        return result.Buffer;
    }
}

public sealed class AdlistConcurrencyTests : IDisposable
{
    private readonly SkjoldFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Concurrent_updates_of_the_same_list_do_not_collide()
    {
        const string url = "https://lists.test/big.txt";
        _factory.Lists.Content[url] = string.Join('\n', Enumerable.Range(0, 20_000).Select(i => $"d{i}.example.com"));
        var client = _factory.CreateAdminClient();
        var created = await (await client.PostJson("/api/adlists", new AdlistInput(url, null))).Read<AdlistResponse>();

        var updater = _factory.Get<AdlistUpdater>();
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => updater.UpdateAsync(created!.Id, TestContext.Current.CancellationToken)));

        var adlist = await client.GetJson<AdlistResponse>($"/api/adlists/{created!.Id}");
        Assert.NotEqual(AdlistUpdateStatus.Error, adlist!.State!.Status);
        Assert.Equal(20_000, adlist.State.Entries);
    }
}
