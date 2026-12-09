using System.Net;
using System.Text.Json;
using Skjold.Dns.Filtering;
using Skjold.Server.Api;
using Skjold.Server.Auth;
using Skjold.Server.Data;
using Skjold.Server.Sync;

namespace Skjold.Server.Tests;

/// <summary>Three instances: alpha starts as the primary, bravo and charlie join it.</summary>
public sealed class PromotionTests : IAsyncLifetime
{
    private readonly SkjoldFactory _alpha = new("alpha");
    private readonly SkjoldFactory _bravo = new("bravo", presetPassword: false);
    private readonly SkjoldFactory _charlie = new("charlie", presetPassword: false);
    private HttpClient _alphaClient = null!;
    private HttpClient _bravoClient = null!;
    private HttpClient _charlieClient = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _alphaClient = _alpha.CreateAdminClient();
        _bravoClient = _bravo.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await _bravo.JoinAsync(_alpha, _bravoClient)).StatusCode);
        _charlieClient = _charlie.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await _charlie.JoinAsync(_alpha, _charlieClient)).StatusCode);
        await WaitFor(async () => (await _alphaClient.GetJson<InstancesResponse>("/api/instances"))!.Members.All(m => m.Connected));
    }

    public ValueTask DisposeAsync()
    {
        _charlie.Dispose();
        _bravo.Dispose();
        _alpha.Dispose();
        return ValueTask.CompletedTask;
    }

    private static async Task<InstanceResponse> Instance(HttpClient client) => (await client.GetJson<InstanceResponse>("/api/instance"))!;

    [Fact]
    public async Task Every_instance_knows_the_whole_group()
    {
        // Including the primary's own entry, so anyone can check anyone's credential after a promotion.
        var ids = new[] { _alpha, _bravo, _charlie }.Select(f => f.Get<ConfigStore>().InstanceId).Order().ToArray();
        Assert.Equal(ids, _charlie.Get<MemberStore>().All.Select(m => m.InstanceId).Order().ToArray());
        Assert.Equal(2, (await _alphaClient.GetJson<InstancesResponse>("/api/instances"))!.Members.Count);
    }

    [Fact]
    public async Task Planned_handover_makes_the_old_primary_a_replica()
    {
        var response = await _bravoClient.PostAsync("/api/instance/promote", null, Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = (await response.Read<PromoteResult>())!;
        Assert.True(result.HandedOver);
        Assert.Equal("alpha", result.OldPrimaryName);

        var bravo = await Instance(_bravoClient);
        Assert.Equal(InstanceRole.Primary, bravo.Role);
        Assert.Equal(1, bravo.Term);

        var alpha = await Instance(_alphaClient);
        Assert.Equal(InstanceRole.Replica, alpha.Role);
        Assert.Equal(_bravo.Address, alpha.PrimaryUrl);
        await WaitFor(async () => (await Instance(_charlieClient)).PrimaryUrl == _bravo.Address);
        await WaitFor(async () => (await _bravoClient.GetJson<InstancesResponse>("/api/instances"))!.Members is { Count: 2 } m && m.All(x => x.Connected));

        // Changes now flow through bravo, from any instance.
        var made = await _alphaClient.PostJson("/api/rules", new RuleInput(ListType.Block, RuleMatch.Exact, "after-handover.example.com"));
        Assert.Equal(HttpStatusCode.Created, made.StatusCode);
        var propagation = JsonSerializer.Deserialize<PropagationResult>(made.Headers.GetValues(SyncHub.PropagationHeader).Single(), Json.Options)!;
        Assert.Equal(3, propagation.Instances.Count);
        Assert.All(propagation.Instances, i => Assert.Equal(PropagationState.Applied, i.State));
        Assert.Equal("after-handover.example.com", Assert.Single((await _charlieClient.GetJson<List<Rule>>("/api/rules"))!).Value);
    }

    [Fact]
    public async Task Old_primary_that_was_away_asks_before_rejoining()
    {
        await _alphaClient.PostJson("/api/rules", new RuleInput(ListType.Block, RuleMatch.Exact, "before.example.com"));
        _alpha.Down = true;

        var result = await (await _bravoClient.PostAsync("/api/instance/promote", null, Token)).Read<PromoteResult>();
        Assert.False(result!.HandedOver);
        await WaitFor(async () => (await Instance(_charlieClient)).PrimaryUrl == _bravo.Address);
        await _bravoClient.PostJson("/api/rules", new RuleInput(ListType.Block, RuleMatch.Exact, "while-away.example.com"));

        // alpha comes back, still thinking it's the primary, and asks the others to follow it.
        _alpha.Down = false;
        Assert.Equal(InstanceRole.Primary, (await Instance(_alphaClient)).Role);
        await _alpha.Get<GroupKeeper>().CheckMembersAsync(Token);

        // They answer with bravo, so alpha knows it was replaced, and waits for its user.
        var alpha = await Instance(_alphaClient);
        Assert.Equal(InstanceRole.Primary, alpha.Role);
        Assert.Equal("bravo", alpha.Superseded!.Name);
        Assert.Equal(_bravo.Address, alpha.Superseded.Url);
        Assert.Equal(HttpStatusCode.Conflict,
            (await _alphaClient.PostJson("/api/rules", new RuleInput(ListType.Block, RuleMatch.Exact, "refused.example.com"))).StatusCode);

        // DNS still uses alpha's own settings until then.
        Assert.Equal("before.example.com", Assert.Single((await _alphaClient.GetJson<List<Rule>>("/api/rules"))!).Value);

        var rejoined = await _alphaClient.PostAsync("/api/instance/rejoin", null, Token);
        Assert.Equal(HttpStatusCode.OK, rejoined.StatusCode);
        await WaitFor(async () => (await _alphaClient.GetJson<List<Rule>>("/api/rules"))!.Count == 2);
        alpha = await Instance(_alphaClient);
        Assert.Equal(InstanceRole.Replica, alpha.Role);
        Assert.Null(alpha.Superseded);
        Assert.Equal(1, alpha.Term);
    }

    [Fact]
    public async Task New_primary_tells_a_returning_old_primary()
    {
        _alpha.Down = true;
        await _bravoClient.PostAsync("/api/instance/promote", null, Token);
        _alpha.Down = false;

        // bravo's regular check reaches alpha, which isn't connected to it.
        Assert.True(await _bravo.Get<GroupKeeper>().CheckMembersAsync(Token) >= 1);
        Assert.Equal("bravo", (await Instance(_alphaClient)).Superseded?.Name);

        // A replaced primary sends members away instead of serving them.
        var credential = _charlie.Get<ConfigStore>().MemberCredential!;
        var asMember = _alpha.CreateClient();
        asMember.DefaultRequestHeaders.Authorization = new("Bearer", credential);
        Assert.Equal(HttpStatusCode.Conflict, (await asMember.GetAsync("/api/sync/snapshot", Token)).StatusCode);
    }

    [Fact]
    public async Task Members_that_were_down_follow_when_they_come_back()
    {
        _charlie.Down = true;
        await _bravoClient.PostAsync("/api/instance/promote", null, Token);
        Assert.Equal(_alpha.Address, (await Instance(_charlieClient)).PrimaryUrl); // didn't hear about it

        _charlie.Down = false;
        await _bravo.Get<GroupKeeper>().CheckMembersAsync(Token);
        Assert.Equal(_bravo.Address, (await Instance(_charlieClient)).PrimaryUrl);
        await WaitFor(async () => (await _bravoClient.GetJson<InstancesResponse>("/api/instances"))!.Members.All(m => m.Connected));
    }

    [Fact]
    public async Task Only_a_replica_with_a_session_can_be_promoted()
    {
        Assert.Equal(HttpStatusCode.Conflict, (await _alphaClient.PostAsync("/api/instance/promote", null, Token)).StatusCode);

        var withKey = _bravo.CreateClient();
        withKey.DefaultRequestHeaders.Authorization = new("Bearer", _alpha.CreateApiKey());
        await WaitFor(async () => (await withKey.GetAsync("/api/status", Token)).StatusCode == HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.Forbidden, (await withKey.PostAsync("/api/instance/promote", null, Token)).StatusCode);
    }

    [Fact]
    public async Task Following_an_outranked_primary_is_refused()
    {
        await _bravoClient.PostAsync("/api/instance/promote", null, Token); // term 1
        await WaitFor(async () => (await Instance(_charlieClient)).PrimaryUrl == _bravo.Address);
        var keeper = _charlie.Get<GroupKeeper>();
        var stale = await keeper.HandleFollowAsync(_alpha.Get<ConfigStore>().InstanceId,
            new FollowRequest(_alpha.Get<ConfigStore>().InstanceId, "alpha", _alpha.Address, 0, 1));
        Assert.Equal(FollowOutcome.FollowsNewer, stale.Outcome);
        Assert.Equal("bravo", stale.Primary!.Name);
        Assert.Equal(_bravo.Address, (await Instance(_charlieClient)).PrimaryUrl);
    }

    private static async Task WaitFor(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 100; i++)
        {
            if (await condition())
                return;
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        Assert.Fail("Condition not met in time");
    }
}
