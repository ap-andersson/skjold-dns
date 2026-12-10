using System.Net;
using System.Net.Http.Headers;
using Skjold.Server.Api;
using Skjold.Server.Auth;
using Skjold.Server.Data;

namespace Skjold.Server.Tests;

public sealed class AuthTests : IDisposable
{
    private readonly SkjoldFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Anonymous_callers_get_401_except_for_open_endpoints()
    {
        var anonymous = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/status", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/querylog", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anonymous.PostJson("/api/rules", new RuleInput(Skjold.Dns.Filtering.ListType.Block, Skjold.Dns.Filtering.RuleMatch.Exact, "x.example.com"))).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync("/api/health", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync("/openapi/v1.json", TestContext.Current.CancellationToken)).StatusCode);
        // The SPA fallback is anonymous: no wwwroot in tests, so it's a 404 rather than a 401.
        Assert.NotEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/queries", TestContext.Current.CancellationToken)).StatusCode);

        var state = await anonymous.GetJson<AuthState>("/api/auth/state");
        Assert.False(state!.SetupRequired);
        Assert.False(state.Authenticated);
    }

    [Fact]
    public async Task Login_logout_and_wrong_password()
    {
        var client = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostJson("/api/auth/login", new LoginRequest("nope-nope"))).StatusCode);

        var login = await client.PostJson("/api/auth/login", new LoginRequest(SkjoldFactory.AdminPassword));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Contains(login.Headers.GetValues("Set-Cookie"), c => c.StartsWith(AuthSetup.CookieName) && c.Contains("httponly") && c.Contains("samesite=strict"));
        Assert.True((await login.Read<AuthState>())!.Authenticated);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/status", TestContext.Current.CancellationToken)).StatusCode);

        await client.PostAsync("/api/auth/logout", null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/status", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task Repeated_wrong_passwords_are_throttled()
    {
        var client = _factory.CreateClient();
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostJson("/api/auth/login", new LoginRequest("wrong-" + i))).StatusCode);
        var blocked = await client.PostJson("/api/auth/login", new LoginRequest(SkjoldFactory.AdminPassword));
        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
        Assert.True(blocked.Headers.RetryAfter is not null);
    }

    [Fact]
    public async Task Changes_without_the_csrf_header_are_refused()
    {
        var client = _factory.CreateAdminClient();
        client.DefaultRequestHeaders.Remove(AuthSetup.CsrfHeader);
        var response = await client.DeleteAsync("/api/cache", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/cache", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task Api_keys_read_only_full_and_revoked()
    {
        var admin = _factory.CreateAdminClient();
        var readKey = await (await admin.PostJson("/api/auth/keys", new ApiKeyInput("dashboard", ApiKeyAccess.Read))).Read<CreatedApiKey>();
        var fullKey = await (await admin.PostJson("/api/auth/keys", new ApiKeyInput("script", ApiKeyAccess.Full))).Read<CreatedApiKey>();
        Assert.StartsWith(AuthStore.KeyPrefix, readKey!.Key);
        Assert.Equal(2, (await admin.GetJson<List<ApiKeyInfo>>("/api/auth/keys"))!.Count);

        var reader = KeyClient(readKey.Key);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/api/status", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.DeleteAsync("/api/cache", TestContext.Current.CancellationToken)).StatusCode);

        var writer = KeyClient(fullKey!.Key); // no CSRF header needed with a key
        Assert.Equal(HttpStatusCode.OK, (await writer.DeleteAsync("/api/cache", TestContext.Current.CancellationToken)).StatusCode);
        // Keys can't manage keys or the password.
        Assert.Equal(HttpStatusCode.Forbidden, (await writer.GetAsync("/api/auth/keys", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await writer.PutAsync("/api/auth/password", System.Net.Http.Json.JsonContent.Create(new ChangePasswordRequest(SkjoldFactory.AdminPassword, "new-password-2")),
                TestContext.Current.CancellationToken)).StatusCode);

        // Nor add or remove instances: a joining instance gets the password hash, the keys and a member credential.
        Assert.Equal(HttpStatusCode.Forbidden,
            (await writer.PostAsync("/api/instances/join-codes", null, TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await writer.DeleteAsync($"/api/instances/{Guid.NewGuid()}", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync("/api/instances/join-codes", null, TestContext.Current.CancellationToken)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/auth/keys/{readKey.Info.Id}", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await reader.GetAsync("/api/status", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await KeyClient(fullKey.Key + "x").GetAsync("/api/status", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task Changing_the_password_ends_other_sessions()
    {
        var first = _factory.CreateAdminClient();
        var second = _factory.CreateAdminClient();

        var wrong = await first.PutJson("/api/auth/password", new ChangePasswordRequest("not-it-at-all", "new-password-2"));
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        var tooShort = await first.PutJson("/api/auth/password", new ChangePasswordRequest(SkjoldFactory.AdminPassword, "short"));
        Assert.Equal(HttpStatusCode.BadRequest, tooShort.StatusCode);

        Assert.Equal(HttpStatusCode.NoContent,
            (await first.PutJson("/api/auth/password", new ChangePasswordRequest(SkjoldFactory.AdminPassword, "new-password-2"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await first.GetAsync("/api/status", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await second.GetAsync("/api/status", TestContext.Current.CancellationToken)).StatusCode);

        var fresh = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await fresh.PostJson("/api/auth/login", new LoginRequest("new-password-2"))).StatusCode);
    }

    [Fact]
    public async Task First_run_setup_sets_password_and_name_once()
    {
        using var fresh = new SkjoldFactory(presetPassword: false);
        var client = fresh.CreateClient();
        var state = await client.GetJson<AuthState>("/api/auth/state");
        Assert.True(state!.SetupRequired);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/status", TestContext.Current.CancellationToken)).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostJson("/api/setup", new SetupRequest("short"))).StatusCode);
        var setup = await client.PostJson("/api/setup", new SetupRequest("first-password", "skjold-1"));
        Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
        var after = await setup.Read<AuthState>();
        Assert.True(after!.Authenticated);
        Assert.Equal("skjold-1", after.InstanceName);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/status", TestContext.Current.CancellationToken)).StatusCode);

        // Nobody can take it over afterwards.
        var other = fresh.CreateClient();
        Assert.Equal(HttpStatusCode.Conflict, (await other.PostJson("/api/setup", new SetupRequest("attacker-password"))).StatusCode);
    }

    [Fact]
    public void Password_hashes_verify_and_differ()
    {
        var a = PasswordHasher.Hash("correct horse", iterations: 1000);
        var b = PasswordHasher.Hash("correct horse", iterations: 1000);
        Assert.NotEqual(a, b);
        Assert.True(PasswordHasher.Verify("correct horse", a));
        Assert.False(PasswordHasher.Verify("correct horsE", a));
        Assert.False(PasswordHasher.Verify("correct horse", "garbage"));
    }

    private HttpClient KeyClient(string key)
    {
        var client = _factory.CreateDefaultClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return client;
    }
}
