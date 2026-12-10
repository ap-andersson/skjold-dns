using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication;
using Skjold.Server.Auth;
using Skjold.Server.Data;
using Skjold.Server.Services;

namespace Skjold.Server.Api;

public sealed record AuthState(bool SetupRequired, bool Authenticated, string? Access, string? Method, string InstanceName);

public sealed record SetupRequest(string Password, string? InstanceName = null);

public sealed record LoginRequest(string Password);

public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);

public sealed record ApiKeyInput(string Name, ApiKeyAccess Access = ApiKeyAccess.Read);

/// <summary>A new key. <see cref="Key"/> is shown this one time only.</summary>
public sealed record CreatedApiKey(string Key, ApiKeyInfo Info);

public sealed record HealthResponse(string Status);

public static class AuthEndpoints
{
    public const int MinPasswordLength = 8;

    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/health", () => new HealthResponse("ok"))
            .AllowAnonymous().WithTags("Status").WithSummary("Liveness check, open without login");

        var group = app.MapGroup("/api/auth").WithTags("Authentication");

        group.MapGet("/state", (HttpContext http, AuthStore store, ConfigStore config) => StateOf(http.User, store, config))
            .AllowAnonymous().WithSummary("Whether this instance needs setup, and whether the caller is logged in");

        app.MapPost("/api/setup", async (SetupRequest request, HttpContext http, AuthStore store, ConfigStore config) =>
        {
            if (store.HasPassword)
                return ApiExtensions.Conflict("This instance is already set up. Log in instead.");
            if ((request.Password ?? "").Length < MinPasswordLength)
                return ApiExtensions.ValidationError("password", $"Use at least {MinPasswordLength} characters");
            var name = request.InstanceName?.Trim();
            if (name is { Length: > 64 })
                return ApiExtensions.ValidationError("instanceName", "Use at most 64 characters");

            await store.SetPasswordAsync(request.Password!);
            if (!string.IsNullOrEmpty(name) && name != config.Local.Name)
                await config.UpdateLocalAsync(config.Local with { Name = name });
            var principal = AuthSetup.SessionPrincipal(store.Stamp);
            await SignInAsync(http, principal);
            return Results.Ok(StateOf(principal, store, config));
        }).AllowAnonymous().WithTags("Authentication").Produces<AuthState>().ProducesValidationProblem()
            .WithSummary("First run: set the admin password (and optionally the instance name) and log in");

        group.MapPost("/login", async (LoginRequest request, HttpContext http, AuthStore store, ConfigStore config, LoginThrottle throttle) =>
        {
            var address = http.Connection.RemoteIpAddress;
            if (throttle.RetryAfter(address) is { } wait)
            {
                http.Response.Headers.RetryAfter = ((int)Math.Ceiling(wait.TotalSeconds)).ToString();
                return Results.Problem(statusCode: StatusCodes.Status429TooManyRequests, title: "Too many attempts",
                    detail: $"Wait {Math.Ceiling(wait.TotalSeconds)} seconds and try again.");
            }

            if (!store.HasPassword)
                return ApiExtensions.Conflict("This instance has no password yet. Set one up first.");
            if (!store.VerifyPassword(request.Password ?? ""))
            {
                throttle.Failed(address);
                return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Wrong password");
            }

            throttle.Succeeded(address);
            var principal = AuthSetup.SessionPrincipal(store.Stamp);
            await SignInAsync(http, principal);
            return Results.Ok(StateOf(principal, store, config));
        }).AllowAnonymous().Produces<AuthState>().ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status429TooManyRequests).WithSummary("Log in with the admin password (sets a session cookie)");

        group.MapPost("/logout", async (HttpContext http) =>
        {
            await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.NoContent();
        }).AllowAnonymous().WithSummary("End this session");

        group.MapPut("/password", async (ChangePasswordRequest request, HttpContext http, AuthStore store, EventLog events) =>
        {
            if (!store.VerifyPassword(request.CurrentPassword ?? ""))
                return ApiExtensions.ValidationError("currentPassword", "That isn't the current password");
            if ((request.NewPassword ?? "").Length < MinPasswordLength)
                return ApiExtensions.ValidationError("newPassword", $"Use at least {MinPasswordLength} characters");

            await store.SetPasswordAsync(request.NewPassword!);
            // Other sessions end (their stamp no longer matches); keep this one going.
            await SignInAsync(http, AuthSetup.SessionPrincipal(store.Stamp));
            events.Info("Login", "The admin password was changed. Other sessions were logged out.");
            return Results.NoContent();
        }).RequireAuthorization(AuthSetup.SessionOnlyPolicy).GroupWrite().ProducesValidationProblem()
            .WithSummary("Change the admin password (for the whole group). Ends every other session.");

        var keys = group.MapGroup("/keys").RequireAuthorization(AuthSetup.SessionOnlyPolicy);

        keys.MapGet("/", (AuthStore store) => store.Keys).WithSummary("API keys (only through a logged-in session)");

        keys.MapPost("/", async (ApiKeyInput input, AuthStore store, EventLog events) =>
        {
            var name = input.Name?.Trim() ?? "";
            if (name.Length is 0 or > 64)
                return ApiExtensions.ValidationError("name", "Give the key a name (at most 64 characters)");
            var (secret, info) = await store.CreateKeyAsync(name, input.Access);
            events.Info("Login", $"API key \"{name}\" created ({(input.Access == ApiKeyAccess.Read ? "read only" : "full access")}).");
            return Results.Created($"/api/auth/keys/{info.Id}", new CreatedApiKey(secret, info));
        }).GroupWrite().Produces<CreatedApiKey>(StatusCodes.Status201Created).ProducesValidationProblem()
            .WithSummary("Create an API key. The key is returned once; only a hash is kept.");

        keys.MapDelete("/{id}", async (string id, AuthStore store, EventLog events) =>
        {
            var name = store.Keys.FirstOrDefault(k => k.Id == id)?.Name;
            if (!await store.DeleteKeyAsync(id))
                return Results.NotFound();
            events.Info("Login", $"API key \"{name}\" revoked.");
            return Results.NoContent();
        })
            .GroupWrite().WithSummary("Revoke an API key");
    }

    private static Task SignInAsync(HttpContext http, ClaimsPrincipal principal) =>
        http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal,
            new AuthenticationProperties { IsPersistent = true });

    private static AuthState StateOf(ClaimsPrincipal user, AuthStore store, ConfigStore config)
    {
        var authenticated = user.Identity?.IsAuthenticated == true;
        return new AuthState(!store.HasPassword, authenticated,
            authenticated ? user.FindFirstValue(SkjoldClaims.Access) : null,
            authenticated ? user.FindFirstValue(SkjoldClaims.Method) : null,
            config.Local.Name);
    }
}
