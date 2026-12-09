using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.Options;

namespace Skjold.Server.Auth;

public static class SkjoldClaims
{
    /// <summary>"Full" or "Read".</summary>
    public const string Access = "skjold:access";
    /// <summary>"Session" (logged in through the UI), "ApiKey" or "Member" (another instance of the group).</summary>
    public const string Method = "skjold:method";
    public const string Stamp = "skjold:stamp";
    public const string KeyId = "skjold:key";
    public const string InstanceId = "skjold:instance";

    public const string Session = "Session";
    public const string ApiKey = "ApiKey";
    public const string Member = "Member";
}

public static class AuthSetup
{
    public const string Scheme = "Skjold";
    public const string ApiKeyScheme = "SkjoldApiKey";
    public const string SessionOnlyPolicy = "SessionOnly";
    public const string MemberOnlyPolicy = "MemberOnly";
    public const string CookieName = "skjold_session";

    /// <summary>Requests that change something must carry this header, unless they use an API key (blocks form-based CSRF).</summary>
    public const string CsrfHeader = "X-Skjold";

    public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(30);

    public static IServiceCollection AddSkjoldAuth(this IServiceCollection services, Func<IServiceProvider, string> dataDir)
    {
        services.AddSingleton<AuthStore>();
        services.AddSingleton<LoginThrottle>();

        // Session cookies stay valid across restarts because the signing keys live in the data dir.
        services.AddDataProtection().SetApplicationName("SkjoldDNS");
        services.AddSingleton<IConfigureOptions<KeyManagementOptions>>(sp => new ConfigureOptions<KeyManagementOptions>(o =>
            o.XmlRepository = new Microsoft.AspNetCore.DataProtection.Repositories.FileSystemXmlRepository(
                new DirectoryInfo(Path.Combine(dataDir(sp), "keys")), sp.GetRequiredService<ILoggerFactory>())));

        services.AddAuthentication(Scheme)
            .AddPolicyScheme(Scheme, "Session or API key", o => o.ForwardDefaultSelector = context =>
                context.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                    ? ApiKeyScheme
                    : CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(o =>
            {
                o.Cookie.Name = CookieName;
                o.Cookie.HttpOnly = true;
                o.Cookie.SameSite = SameSiteMode.Strict;
                o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                o.ExpireTimeSpan = SessionLifetime;
                o.SlidingExpiration = true;
                o.Events.OnRedirectToLogin = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                };
                o.Events.OnRedirectToAccessDenied = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.CompletedTask;
                };
                o.Events.OnValidatePrincipal = context =>
                {
                    // A changed password (or a reset) ends every session that was started before.
                    var store = context.HttpContext.RequestServices.GetRequiredService<AuthStore>();
                    if (!store.HasPassword || context.Principal?.FindFirstValue(SkjoldClaims.Stamp) != store.Stamp)
                        context.RejectPrincipal();
                    return Task.CompletedTask;
                };
            })
            .AddScheme<AuthenticationSchemeOptions, ApiKeyHandler>(ApiKeyScheme, null);

        services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
            .AddPolicy(SessionOnlyPolicy, p => p.RequireAuthenticatedUser().RequireClaim(SkjoldClaims.Method, SkjoldClaims.Session))
            .AddPolicy(MemberOnlyPolicy, p => p.RequireAuthenticatedUser().RequireClaim(SkjoldClaims.Method, SkjoldClaims.Member));
        return services;
    }

    public static ClaimsPrincipal SessionPrincipal(string stamp) => new(new ClaimsIdentity(
        [
            new Claim(SkjoldClaims.Access, nameof(ApiKeyAccess.Full)),
            new Claim(SkjoldClaims.Method, SkjoldClaims.Session),
            new Claim(SkjoldClaims.Stamp, stamp),
            new Claim(ClaimTypes.Name, "admin"),
        ], CookieAuthenticationDefaults.AuthenticationScheme));

    /// <summary>
    /// Runs after authentication: read-only keys may only read, and cookie/anonymous requests that change
    /// something must carry the <see cref="CsrfHeader"/> (a cross-site form or image can't add headers).
    /// </summary>
    public static IApplicationBuilder UseSkjoldRequestGuard(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        var request = context.Request;
        if (request.Path.StartsWithSegments("/api") && !HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)
            && !HttpMethods.IsOptions(request.Method))
        {
            var user = context.User;
            var method = user.FindFirstValue(SkjoldClaims.Method);
            var viaKey = method is SkjoldClaims.ApiKey or SkjoldClaims.Member;
            if (viaKey && user.FindFirstValue(SkjoldClaims.Access) != nameof(ApiKeyAccess.Full))
            {
                await Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Read-only API key",
                    detail: "This key can only read. Create a key with full access to make changes.").ExecuteAsync(context);
                return;
            }

            if (!viaKey && !request.Headers.ContainsKey(CsrfHeader))
            {
                await Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Missing header",
                    detail: $"Requests that change something need the {CsrfHeader} header, or an API key.").ExecuteAsync(context);
                return;
            }
        }

        await next();
    });
}

/// <summary>Authenticates "Authorization: Bearer skj_…" API keys and "skm_…" member credentials.</summary>
public sealed class ApiKeyHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, AuthStore store,
    Skjold.Server.Sync.MemberStore members)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(AuthenticateResult.NoResult());

        var presented = header["Bearer ".Length..].Trim();
        if (presented.StartsWith(Skjold.Server.Sync.MemberStore.CredentialPrefix, StringComparison.Ordinal))
        {
            var member = members.Validate(presented);
            if (member is null)
                return Task.FromResult(AuthenticateResult.Fail("This instance is not a member of the group (removed?)"));
            // A change relayed by a member acts with the caller's rights on that instance (checked there).
            var relayedFor = Request.Headers[Skjold.Server.Sync.GroupWrites.RelayedForHeader].ToString();
            var method = relayedFor is SkjoldClaims.Session or SkjoldClaims.ApiKey ? relayedFor : SkjoldClaims.Member;
            var memberIdentity = new ClaimsIdentity(
                [
                    new Claim(SkjoldClaims.Access, nameof(ApiKeyAccess.Full)),
                    new Claim(SkjoldClaims.Method, method),
                    new Claim(SkjoldClaims.InstanceId, member.InstanceId.ToString()),
                    new Claim(ClaimTypes.Name, member.Name),
                ], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(memberIdentity), Scheme.Name)));
        }

        var key = store.Validate(presented);
        if (key is null)
            return Task.FromResult(AuthenticateResult.Fail("Unknown or revoked API key"));

        var identity = new ClaimsIdentity(
            [
                new Claim(SkjoldClaims.Access, key.Access.ToString()),
                new Claim(SkjoldClaims.Method, SkjoldClaims.ApiKey),
                new Claim(SkjoldClaims.KeyId, key.Id),
                new Claim(ClaimTypes.Name, key.Name),
            ], Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}

/// <summary>After 5 wrong passwords within 5 minutes, an address must wait 30 seconds per further attempt.</summary>
public sealed class LoginThrottle(TimeProvider time)
{
    private const int FreeAttempts = 5;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Lockout = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<IPAddress, (int Failures, DateTimeOffset First, DateTimeOffset LastFailure)> _failures = new();

    /// <summary>How long the address must still wait, or null when it may try.</summary>
    public TimeSpan? RetryAfter(IPAddress? address)
    {
        if (!_failures.TryGetValue(address ?? IPAddress.None, out var entry))
            return null;
        var now = time.GetUtcNow();
        if (now - entry.First > Window)
            return null;
        if (entry.Failures < FreeAttempts)
            return null;
        var wait = entry.LastFailure + Lockout - now;
        return wait > TimeSpan.Zero ? wait : null;
    }

    /// <summary>Unknown addresses share one bucket, so they are throttled too.</summary>
    public void Failed(IPAddress? address)
    {
        var now = time.GetUtcNow();
        _failures.AddOrUpdate(address ?? IPAddress.None, _ => (1, now, now),
            (_, e) => now - e.First > Window ? (1, now, now) : (e.Failures + 1, e.First, now));
    }

    public void Succeeded(IPAddress? address) => _failures.TryRemove(address ?? IPAddress.None, out _);
}
