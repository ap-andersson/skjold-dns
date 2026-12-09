using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Skjold.Dns.Filtering;
using Skjold.Server.Api;
using Skjold.Server.Auth;
using Skjold.Server.Data;
using Skjold.Server.Sync;

namespace Skjold.Server.Tests;

public sealed class SyncTests : IDisposable
{
    private readonly SkjoldFactory _primary = new("primary");
    private readonly SkjoldFactory _replica = new("replica", presetPassword: false);
    private readonly HttpClient _primaryClient;

    public SyncTests() => _primaryClient = _primary.CreateAdminClient();

    public void Dispose()
    {
        _replica.Dispose();
        _primary.Dispose();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>Joins from the replica's first-run screen and waits for its live stream; returns the logged-in client.</summary>
    private async Task<HttpClient> JoinAsync()
    {
        var client = _replica.CreateClient();
        var response = await _replica.JoinAsync(_primary, client);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await WaitFor(async () => (await _primaryClient.GetJson<InstancesResponse>("/api/instances"))!.Members.Single().Connected);
        return client;
    }

    private static PropagationResult? Propagation(HttpResponseMessage response) =>
        response.Headers.TryGetValues(SyncHub.PropagationHeader, out var values)
            ? JsonSerializer.Deserialize<PropagationResult>(values.Single(), Json.Options)
            : null;

    // ---------- joining ----------

    [Fact]
    public async Task Joining_copies_config_password_and_keys_and_logs_in()
    {
        await _primaryClient.PostJson("/api/rules", new RuleInput(ListType.Block, RuleMatch.Exact, "synced.example.com"));
        var key = _primary.CreateApiKey(ApiKeyAccess.Read);
        Assert.True((await _replica.CreateClient().GetJson<AuthState>("/api/auth/state"))!.SetupRequired);

        var client = await JoinAsync();

        var instance = await client.GetJson<InstanceResponse>("/api/instance");
        Assert.Equal(InstanceRole.Replica, instance!.Role);
        Assert.Equal(_primary.Address, instance.PrimaryUrl);
        Assert.Equal(_replica.Address, instance.PublicUrl);
        Assert.Equal("primary", instance.Sync.PrimaryName);
        Assert.Equal("synced.example.com", Assert.Single((await client.GetJson<List<Rule>>("/api/rules"))!).Value);

        // The group's password and keys work here now.
        Assert.False((await _replica.CreateClient().GetJson<AuthState>("/api/auth/state"))!.SetupRequired);
        _replica.CreateAdminClient().Dispose();
        var keyClient = _replica.CreateClient();
        keyClient.DefaultRequestHeaders.Authorization = new("Bearer", key);
        Assert.Equal(HttpStatusCode.OK, (await keyClient.GetAsync("/api/status", Token)).StatusCode);

        // The primary lists it, connected and up to date.
        var member = Assert.Single((await _primaryClient.GetJson<InstancesResponse>("/api/instances"))!.Members);
        Assert.Equal("replica", member.Name);
        Assert.Equal(_replica.Address, member.Url);
        Assert.True(member.Connected);
        Assert.Equal(_primary.Get<ConfigStore>().Version, member.AppliedVersion);
        Assert.NotNull(member.ClockOffsetMs);
        Assert.Equal(_primary.Address, (await _primaryClient.GetJson<InstanceResponse>("/api/instance"))!.PublicUrl);
        await WaitFor(async () => (await client.GetJson<InstanceResponse>("/api/instance"))!.Sync.Connected);
    }

    [Fact]
    public async Task A_member_that_is_already_up_to_date_counts_as_up_to_date()
    {
        // As after the primary restarts: the member reconnects with the current version, so nothing is
        // sent and it confirms nothing. The primary must still know which version it runs.
        var hub = _primary.Get<SyncHub>();
        var id = Guid.NewGuid();
        var credential = await _primary.Get<MemberStore>().AddAsync(id, "returning", null);
        var etag = hub.Snapshot().ETag;
        var version = _primary.Get<ConfigStore>().Version;
        var member = _primary.CreateClient();
        member.DefaultRequestHeaders.Authorization = new("Bearer", credential);

        using (var poll = new HttpRequestMessage(HttpMethod.Get, "/api/sync/snapshot"))
        {
            poll.Headers.TryAddWithoutValidation("If-None-Match", etag);
            Assert.Equal(HttpStatusCode.NotModified, (await member.SendAsync(poll, Token)).StatusCode);
        }
        Assert.Equal(version, hub.Get(id)?.AppliedVersion);

        var other = Guid.NewGuid();
        var otherCredential = await _primary.Get<MemberStore>().AddAsync(other, "returning-live", null);
        member.DefaultRequestHeaders.Authorization = new("Bearer", otherCredential);
        using var stream = new HttpRequestMessage(HttpMethod.Get, "/api/sync/events");
        stream.Headers.TryAddWithoutValidation("Last-Event-ID", hub.Snapshot().ETag);
        using var response = await member.SendAsync(stream, HttpCompletionOption.ResponseHeadersRead, Token);
        await WaitFor(() => Task.FromResult(hub.Get(other)?.AppliedVersion == _primary.Get<ConfigStore>().Version));
    }

    [Fact]
    public async Task Join_codes_work_once()
    {
        using var admin = _primary.CreateAdminClient();
        var code = (await (await admin.PostJson("/api/instances/join-codes", new JoinCodeInput())).Read<JoinCodeResponse>())!.Code;
        Assert.Matches("^[2-9A-HJKMNP-Z]{4}-[2-9A-HJKMNP-Z]{4}-[2-9A-HJKMNP-Z]{4}$", code);

        // Forgiving about case and dashes.
        var sloppy = code.Replace("-", " ").ToLowerInvariant();
        Assert.Equal(HttpStatusCode.OK, (await _replica.JoinAsync(_primary, code: sloppy)).StatusCode);

        using var third = new SkjoldFactory("third", presetPassword: false);
        var again = await third.JoinAsync(_primary, code: code);
        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
        Assert.Contains("didn't accept the code", await again.Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public void Join_codes_expire_after_ten_minutes()
    {
        var time = new FakeTimeProvider();
        var codes = new JoinCodes(time);
        var (first, _) = codes.Create();
        var (second, _) = codes.Create();
        time.Advance(TimeSpan.FromMinutes(9));
        Assert.True(codes.TryUse(first));
        time.Advance(TimeSpan.FromMinutes(2));
        Assert.False(codes.TryUse(second));
        Assert.False(codes.TryUse(""));
    }

    [Fact]
    public async Task Joining_an_unreachable_primary_explains_the_problem()
    {
        var client = _replica.CreateClient();
        var response = await client.PostJson("/api/join", new JoinInput("10.255.255.1", "AAAA-BBBB-CCCC")); // nothing listens there
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.True((await client.GetJson<AuthState>("/api/auth/state"))!.SetupRequired);
    }

    [Fact]
    public async Task Joining_an_instance_that_is_set_up_needs_a_session()
    {
        var anonymous = _primary.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anonymous.PostJson("/api/join", new JoinInput("other.test", "AAAA-BBBB-CCCC"))).StatusCode);

        var withKey = _primary.CreateClient();
        withKey.DefaultRequestHeaders.Authorization = new("Bearer", _primary.CreateApiKey());
        Assert.Equal(HttpStatusCode.Forbidden, (await withKey.PostJson("/api/join", new JoinInput("other.test", "AAAA-BBBB-CCCC"))).StatusCode);
    }

    [Fact]
    public async Task A_primary_with_members_cannot_join_elsewhere()
    {
        await JoinAsync();
        using var other = new SkjoldFactory("other");
        var response = await _primary.JoinAsync(other, _primaryClient);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Sync_endpoints_only_accept_members()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _primary.CreateClient().GetAsync("/api/sync/snapshot", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _primaryClient.GetAsync("/api/sync/snapshot", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _primaryClient.GetAsync("/api/sync/events", Token)).StatusCode);
        var withKey = _primary.CreateClient();
        withKey.DefaultRequestHeaders.Authorization = new("Bearer", _primary.CreateApiKey());
        Assert.Equal(HttpStatusCode.Forbidden, (await withKey.GetAsync("/api/sync/snapshot", Token)).StatusCode);
        var fake = _primary.CreateClient();
        fake.DefaultRequestHeaders.Authorization = new("Bearer", $"skm_{Guid.NewGuid():N}.nope");
        Assert.Equal(HttpStatusCode.Unauthorized, (await fake.GetAsync("/api/sync/snapshot", Token)).StatusCode);
    }

    // ---------- instant sync ----------

    [Fact]
    public async Task Changes_on_the_primary_reach_the_replica_before_the_response()
    {
        var replicaClient = await JoinAsync();

        var response = await _primaryClient.PostJson("/api/rules", new RuleInput(ListType.Block, RuleMatch.Exact, "synced.example.com"));
        var propagation = Propagation(response);
        Assert.NotNull(propagation);
        Assert.All(propagation.Instances, i => Assert.Equal(PropagationState.Applied, i.State));
        Assert.Equal(["primary", "replica"], propagation.Instances.Select(i => i.Name));

        // No waiting: the replica confirmed before the primary answered.
        Assert.Equal("synced.example.com", Assert.Single((await replicaClient.GetJson<List<Rule>>("/api/rules"))!).Value);
        await _primaryClient.PostJson("/api/local-records", new LocalRecordInput("nas.home.example", "10.0.0.5"));
        Assert.Equal(1, _replica.Get<Skjold.Dns.Local.LocalRecordEngine>().Current.Count);
        var settings = await _primaryClient.GetJson<SyncedSettings>("/api/settings");
        await _primaryClient.PutJson("/api/settings", settings! with { Upstreams = ["192.0.2.1"] });
        Assert.Equal(["192.0.2.1"], (await replicaClient.GetJson<SyncedSettings>("/api/settings"))!.Upstreams);
        await WaitFor(async () => (await replicaClient.GetJson<CheckResponse>("/api/check?domain=synced.example.com"))!.Decision == FilterAction.Blocked);

        // Deletes too.
        var rule = (await _primaryClient.GetJson<List<Rule>>("/api/rules"))!.Single();
        await _primaryClient.DeleteAsync($"/api/rules/{rule.Id}", Token);
        Assert.Empty((await replicaClient.GetJson<List<Rule>>("/api/rules"))!);
    }

    [Fact]
    public async Task Changes_on_a_replica_are_made_on_the_primary()
    {
        var replicaClient = await JoinAsync();

        var response = await replicaClient.PostJson("/api/rules", new RuleInput(ListType.Block, RuleMatch.Exact, "from-replica.example.com"));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("from-replica.example.com", (await response.Read<Rule>())!.Value);
        Assert.All(Propagation(response)!.Instances, i => Assert.Equal(PropagationState.Applied, i.State));

        Assert.Equal("from-replica.example.com", Assert.Single((await _primaryClient.GetJson<List<Rule>>("/api/rules"))!).Value);
        Assert.Equal("from-replica.example.com", Assert.Single((await replicaClient.GetJson<List<Rule>>("/api/rules"))!).Value);

        // Validation errors come back from the primary unchanged.
        var invalid = await replicaClient.PostJson("/api/local-records", new LocalRecordInput("nas.home.example", "not-an-ip"));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        // Read-only keys are still refused on the replica itself.
        var readOnly = _replica.CreateClient();
        readOnly.DefaultRequestHeaders.Authorization = new("Bearer", _primary.CreateApiKey(ApiKeyAccess.Read));
        await WaitFor(async () => (await readOnly.GetAsync("/api/status", Token)).StatusCode == HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await readOnly.PostJson("/api/rules", new RuleInput(ListType.Block, RuleMatch.Exact, "nope.example.com"))).StatusCode);
    }

    [Fact]
    public async Task Pausing_blocking_on_a_replica_pauses_every_instance_until_the_same_moment()
    {
        var replicaClient = await JoinAsync();
        var response = await replicaClient.PostJson("/api/blocking", new BlockingRequest(false, 300));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var onPrimary = (await _primaryClient.GetJson<StatusResponse>("/api/status"))!.Blocking;
        var onReplica = (await replicaClient.GetJson<StatusResponse>("/api/status"))!.Blocking;
        Assert.False(onPrimary.Active);
        Assert.False(onReplica.Active);
        Assert.NotNull(onPrimary.DisabledUntil);
        Assert.Equal(onPrimary.DisabledUntil, onReplica.DisabledUntil);
    }

    [Fact]
    public async Task Password_and_key_changes_reach_the_replica()
    {
        await JoinAsync();
        var key = _primary.CreateApiKey();
        Assert.Equal(HttpStatusCode.NoContent,
            (await _primaryClient.PutJson("/api/auth/password", new ChangePasswordRequest(SkjoldFactory.AdminPassword, "new-group-password"))).StatusCode);

        var client = _replica.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.PostJson("/api/auth/login", new LoginRequest(SkjoldFactory.AdminPassword))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostJson("/api/auth/login", new LoginRequest("new-group-password"))).StatusCode);

        var keyClient = _replica.CreateClient();
        keyClient.DefaultRequestHeaders.Authorization = new("Bearer", key);
        Assert.Equal(HttpStatusCode.OK, (await keyClient.GetAsync("/api/status", Token)).StatusCode);

        var keyId = _primary.Get<AuthStore>().Keys.Single().Id;
        await _primaryClient.DeleteAsync($"/api/auth/keys/{keyId}", Token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await keyClient.GetAsync("/api/status", Token)).StatusCode);
    }

    [Fact]
    public async Task Changing_the_password_on_a_replica_keeps_that_session()
    {
        var replicaClient = await JoinAsync();
        var response = await replicaClient.PutJson("/api/auth/password", new ChangePasswordRequest(SkjoldFactory.AdminPassword, "changed-on-replica"));
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await replicaClient.GetAsync("/api/status", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _primaryClient.GetAsync("/api/status", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await _primary.CreateClient().PostJson("/api/auth/login", new LoginRequest("changed-on-replica"))).StatusCode);

        // Keys made on a replica are shown once there, and work everywhere.
        var created = await (await replicaClient.PostJson("/api/auth/keys", new ApiKeyInput("ha", ApiKeyAccess.Read))).Read<CreatedApiKey>();
        var keyClient = _primary.CreateClient();
        keyClient.DefaultRequestHeaders.Authorization = new("Bearer", created!.Key);
        Assert.Equal(HttpStatusCode.OK, (await keyClient.GetAsync("/api/status", Token)).StatusCode);
    }

    [Fact]
    public async Task Members_that_are_offline_are_reported()
    {
        await JoinAsync();
        await _primary.Get<MemberStore>().AddAsync(Guid.NewGuid(), "ghost", null);

        var response = await _primaryClient.PostJson("/api/rules", new RuleInput(ListType.Block, RuleMatch.Exact, "x.example.com"));
        var states = Propagation(response)!.Instances.ToDictionary(i => i.Name, i => i.State);
        Assert.Equal(PropagationState.Applied, states["replica"]);
        Assert.Equal(PropagationState.Offline, states["ghost"]);
    }

    [Fact]
    public async Task A_primary_alone_adds_no_propagation_header()
    {
        var response = await _primaryClient.PostJson("/api/rules", new RuleInput(ListType.Block, RuleMatch.Exact, "x.example.com"));
        Assert.Null(Propagation(response));
    }

    [Fact]
    public async Task Changes_on_a_replica_fail_clearly_when_the_primary_is_down()
    {
        var replicaClient = await JoinAsync();
        _primary.Down = true;

        var response = await replicaClient.PostJson("/api/rules", new RuleInput(ListType.Block, RuleMatch.Exact, "x.example.com"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("can't be reached", await response.Content.ReadAsStringAsync(Token));

        await _replica.Get<SyncService>().SyncOnceAsync(Token);
        Assert.NotNull((await replicaClient.GetJson<InstanceResponse>("/api/instance"))!.Sync.LastError);
    }

    // ---------- leaving ----------

    [Fact]
    public async Task Removed_member_is_told_at_once_and_can_leave()
    {
        var replicaClient = await JoinAsync();
        var member = Assert.Single((await _primaryClient.GetJson<InstancesResponse>("/api/instances"))!.Members);
        Assert.Equal(HttpStatusCode.NoContent, (await _primaryClient.DeleteAsync($"/api/instances/{member.InstanceId}", Token)).StatusCode);

        // The stream closes, the reconnect is refused.
        await WaitFor(async () => (await replicaClient.GetJson<InstanceResponse>("/api/instance"))!.Sync.Removed);

        var left = await (await replicaClient.PostAsync("/api/instance/leave", null, Token)).Read<LeaveResponse>();
        Assert.Equal(InstanceRole.Primary, left!.Instance.Role);
        Assert.Equal(HttpStatusCode.Created,
            (await replicaClient.PostJson("/api/rules", new RuleInput(ListType.Block, RuleMatch.Exact, "now.example.com"))).StatusCode);
    }

    [Fact]
    public async Task Leaving_tells_the_primary()
    {
        var replicaClient = await JoinAsync();
        var left = await (await replicaClient.PostAsync("/api/instance/leave", null, Token)).Read<LeaveResponse>();
        Assert.True(left!.PrimaryNotified);
        Assert.Empty((await _primaryClient.GetJson<InstancesResponse>("/api/instances"))!.Members);

        // It keeps the group's password and makes its own changes now.
        Assert.Equal(HttpStatusCode.NoContent,
            (await replicaClient.PutJson("/api/auth/password", new ChangePasswordRequest(SkjoldFactory.AdminPassword, "own-password-1"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _primaryClient.GetAsync("/api/status", Token)).StatusCode);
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
