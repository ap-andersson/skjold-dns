using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Skjold.Dns.Server;
using Skjold.Server.Auth;
using Skjold.Server.Data;
using Skjold.Server.Services;
using Skjold.Server.Sync;

namespace Skjold.Server.Api;

public static class InstanceEndpoints
{
    public static void MapInstanceEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api").WithTags("Instances");

        group.MapGet("/instance", (ConfigStore config, SyncService sync) => ToResponse(config, sync))
            .WithSummary("This instance: name, role, sync state");

        group.MapPut("/instance", async (InstanceInput input, ConfigStore config, SyncService sync, EventLog events) =>
        {
            var errors = new Dictionary<string, string[]>();
            if (string.IsNullOrWhiteSpace(input.Name) || input.Name.Trim().Length > 64)
                errors["name"] = ["Required, at most 64 characters"];
            if (!string.IsNullOrWhiteSpace(input.PublicUrl) && !ApiExtensions.IsHttpUrl(input.PublicUrl))
                errors["publicUrl"] = ["Must be an absolute http(s) URL"];
            if (input.QueryLogRetentionDays is < 1 or > 365)
                errors["queryLogRetentionDays"] = ["Must be between 1 and 365"];
            if (input.MaxConcurrentQueries is { } max && !DnsSettings.MaxConcurrentQueriesChoices.Contains(max))
                errors["maxConcurrentQueries"] = [$"Must be one of {string.Join(", ", DnsSettings.MaxConcurrentQueriesChoices)}"];
            if (errors.Count > 0)
                return Results.ValidationProblem(errors);

            var before = config.Local;
            await config.UpdateLocalAsync(config.Local with
            {
                Name = input.Name.Trim(),
                PublicUrl = string.IsNullOrWhiteSpace(input.PublicUrl) ? null : input.PublicUrl.Trim().TrimEnd('/'),
                QueryLogRetentionDays = input.QueryLogRetentionDays,
                MaxConcurrentQueries = input.MaxConcurrentQueries ?? config.Local.MaxConcurrentQueries,
            });
            var changed = SettingsChanges.Describe(before, config.Local);
            if (changed.Count > 0)
                events.Info("Settings", $"This instance's settings changed: {string.Join(", ", changed)}.");
            return Results.Ok(ToResponse(config, sync));
        }).Produces<InstanceResponse>().ProducesValidationProblem().WithSummary("Change this instance's own settings");

        group.MapPost("/instance/sync", async (ConfigStore config, SyncService sync, CancellationToken cancellationToken) =>
        {
            if (config.Local.Role != InstanceRole.Replica)
                return ApiExtensions.Conflict("This instance is the primary; there is nothing to sync from.");
            await sync.SyncOnceAsync(cancellationToken);
            return Results.Ok(ToResponse(config, sync));
        }).Produces<InstanceResponse>().WithSummary("Sync from the primary now");

        group.MapPost("/instance/leave", async (HttpContext http, ConfigStore config, SyncService sync, AuthStore auth,
            CancellationToken cancellationToken) =>
        {
            if (config.Local.Role != InstanceRole.Replica && config.Superseded is null)
                return ApiExtensions.Conflict("This instance isn't part of another instance's group.");
            var told = await sync.LeaveAsync(cancellationToken);
            return Results.Ok(new LeaveResponse(told, ToResponse(config, sync)));
        }).RequireAuthorization(AuthSetup.SessionOnlyPolicy).Produces<LeaveResponse>()
            .WithSummary("Stop copying from the primary. This instance keeps its copy of the config and becomes a standalone primary.");

        group.MapPost("/instance/promote", async (HttpContext http, GroupKeeper keeper, InstanceAddress addresses, CancellationToken cancellationToken) =>
        {
            var input = await OptionalBodyAsync<PromoteInput>(http);
            try
            {
                return Results.Ok(await keeper.PromoteAsync(await addresses.OwnAsync(input?.OwnAddress, http, cancellationToken), cancellationToken));
            }
            catch (PromoteException ex)
            {
                return ApiExtensions.Conflict(ex.Message);
            }
        }).RequireAuthorization(AuthSetup.SessionOnlyPolicy).OptionalJsonBody<PromoteInput>().Produces<PromoteResult>()
            .WithSummary("Make this replica the primary. The old primary hands over if it can be reached; the others follow within seconds.");

        group.MapPost("/instance/rejoin", async (ConfigStore config, GroupKeeper keeper, SyncService sync) =>
        {
            try
            {
                await keeper.RejoinAsync();
                return Results.Ok(ToResponse(config, sync));
            }
            catch (PromoteException ex)
            {
                return ApiExtensions.Conflict(ex.Message);
            }
        }).RequireAuthorization(AuthSetup.SessionOnlyPolicy).Produces<InstanceResponse>()
            .WithSummary("After another instance took over while this one was away: become its replica. Its config replaces this one's.");

        group.MapPost("/join/check", async (JoinCheckInput input, HttpContext http, ConfigStore config, AuthStore auth, MemberStore members,
            InstanceAddress addresses, CancellationToken cancellationToken) =>
        {
            if (CanJoin(http, config, auth, members) is { } refused)
                return refused;
            var primaryUrl = addresses.Normalize(input.PrimaryAddress);
            if (primaryUrl is null)
                return ApiExtensions.ValidationError("primaryAddress", AddressHint);
            if (PlainHttpRefused(primaryUrl, addresses))
                return ApiExtensions.ValidationError("primaryAddress", PlainHttpHint);
            try
            {
                var fingerprint = await CertificatePins.FetchFingerprintAsync(new Uri(primaryUrl), TimeSpan.FromSeconds(5), cancellationToken);
                return Results.Ok(new JoinCheckResponse(primaryUrl, fingerprint));
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or IOException or OperationCanceledException
                                           or System.Security.Authentication.AuthenticationException && !cancellationToken.IsCancellationRequested)
            {
                return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "Couldn't reach the primary",
                    detail: $"Can't reach {primaryUrl}: {(ex is OperationCanceledException ? "no answer within 5 seconds" : ex.Message)}");
            }
        }).AllowAnonymous().Produces<JoinCheckResponse>().ProducesValidationProblem()
            .WithSummary("Before joining: the primary's certificate fingerprint, to compare with the one shown next to the join code");

        group.MapPost("/join", async (JoinInput input, HttpContext http, ConfigStore config, AuthStore auth, MemberStore members,
            SyncService sync, InstanceAddress addresses, CancellationToken cancellationToken) =>
        {
            if (CanJoin(http, config, auth, members) is { } refused)
                return refused;

            var errors = new Dictionary<string, string[]>();
            var primaryUrl = addresses.Normalize(input.PrimaryAddress);
            var fingerprint = ServerCertificate.Normalize(input.Fingerprint);
            if (primaryUrl is null)
                errors["primaryAddress"] = [AddressHint];
            else if (PlainHttpRefused(primaryUrl, addresses))
                errors["primaryAddress"] = [PlainHttpHint];
            else if (primaryUrl.StartsWith("https://", StringComparison.Ordinal) && fingerprint is null)
                errors["fingerprint"] = ["Check the primary's certificate first, and compare it with the one shown on the primary"];
            if (JoinCodes.Normalize(input.Code).Length == 0)
                errors["code"] = ["Enter the join code shown on the primary"];
            var name = string.IsNullOrWhiteSpace(input.Name) ? config.Local.Name : input.Name.Trim();
            if (name.Length > 64)
                errors["name"] = ["Use at most 64 characters"];
            if (errors.Count > 0)
                return Results.ValidationProblem(errors);
            var ownUrl = await addresses.OwnAsync(input.OwnAddress, http, cancellationToken);

            try
            {
                await sync.JoinAsync(primaryUrl!, input.Code, name, ownUrl, fingerprint, cancellationToken);
            }
            catch (JoinException ex)
            {
                return Results.Problem(statusCode: ex.StatusCode, title: "Couldn't join", detail: ex.Message);
            }

            // The code came from an admin of the group, so whoever used it is logged in here with the group's password.
            await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, AuthSetup.SessionPrincipal(auth.Stamp),
                new AuthenticationProperties { IsPersistent = true });
            return Results.Ok(ToResponse(config, sync));
        }).AllowAnonymous().Produces<InstanceResponse>().ProducesValidationProblem()
            .WithSummary("Join another instance's group as a replica, with a join code made there. Replaces this instance's config, password and API keys.");

        group.MapGet("/instances", (ConfigStore config, SyncService sync, MemberStore members, SyncHub hub) =>
            new InstancesResponse(ToResponse(config, sync), Members(members, hub)))
            .WithSummary("This instance and the instances that joined it");

        group.MapPost("/instances/join-codes", async (HttpContext http, ConfigStore config, JoinCodes codes, InstanceAddress addresses,
            ServerCertificate certificate, CancellationToken cancellationToken) =>
        {
            var input = await OptionalBodyAsync<JoinCodeInput>(http);
            if (config.Local.Role == InstanceRole.Replica)
                return ApiExtensions.Conflict("Join codes are made on the primary.");
            if (config.Superseded is { } superseded)
                return ApiExtensions.Conflict($"{superseded.Name} is the primary now. Make join codes there.");
            // Remember how the others reach this instance. One from before HTTPS (http://) is replaced once HTTPS is on.
            var address = await addresses.OwnAsync(input?.OwnAddress, http, cancellationToken);
            var stored = config.Local.PublicUrl;
            if (address is not null && (stored is null || (addresses.HttpsPort is not null && stored.StartsWith("http://", StringComparison.Ordinal))))
                await config.UpdateLocalAsync(config.Local with { PublicUrl = address });
            var (code, expiresAt) = codes.Create();
            return Results.Ok(new JoinCodeResponse(code, expiresAt, config.Local.PublicUrl ?? address, certificate.Fingerprint));
        }).RequireAuthorization(AuthSetup.SessionOnlyPolicy).OptionalJsonBody<JoinCodeInput>().Produces<JoinCodeResponse>()
            // An instance that joins gets the password hash, the API keys and a member credential, so this needs a login.
            .WithSummary("Make a one-time join code (valid 10 minutes) for adding an instance. Needs a login; API keys can't.");

        group.MapDelete("/instances/{id:guid}", async (Guid id, MemberStore members, SyncHub hub, EventLog events) =>
        {
            var name = members.Members.FirstOrDefault(m => m.InstanceId == id)?.Name;
            if (!await members.RemoveAsync(id))
                return Results.NotFound();
            hub.Forget(id);
            events.Ended(GroupKeeper.OfflineKey(id));
            events.Info("Group", $"{name} was removed from the group. DNS on it keeps running with its last copy.");
            return Results.NoContent();
        }).RequireAuthorization(AuthSetup.SessionOnlyPolicy).GroupWrite()
            .WithSummary("Remove an instance from the group. Its credential stops working; DNS on it keeps running with its last copy. Needs a login; API keys can't.");

        var syncGroup = app.MapGroup("/api/sync").WithTags("Sync");

        syncGroup.MapPost("/join", async (JoinRequest request, HttpContext http, ConfigStore config, SyncHub hub,
            MemberStore members, JoinCodes codes, LoginThrottle throttle, EventLog events) =>
        {
            var address = http.Connection.RemoteIpAddress;
            if (throttle.RetryAfter(address) is not null)
                return Results.Problem(statusCode: StatusCodes.Status429TooManyRequests, title: "Too many attempts");
            if (config.Local.Role == InstanceRole.Replica || config.Superseded is not null)
                return ApiExtensions.Conflict($"{config.Local.Name} isn't the primary. Join the primary instead.");
            if (request.InstanceId == config.InstanceId)
                return ApiExtensions.Conflict("An instance can't join itself.");
            if (!codes.TryUse(request.Code))
            {
                throttle.Failed(address);
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Unknown or expired join code");
            }

            var name = string.IsNullOrWhiteSpace(request.Name) ? request.InstanceId.ToString() : request.Name.Trim()[..Math.Min(64, request.Name.Trim().Length)];
            var url = ApiExtensions.IsHttpUrl(request.Url) ? request.Url!.TrimEnd('/') : null;
            await members.EnsureSelfAsync();
            var credential = await members.AddAsync(request.InstanceId, name, url, request.Fingerprint);
            events.Info("Group", $"{name} joined the group{(url is null ? "" : $" ({url})")}.");
            var snapshot = hub.Snapshot();
            hub.Applied(request.InstanceId, snapshot.Version);
            return Results.Ok(new JoinResponse(credential, snapshot));
        }).AllowAnonymous().Produces<JoinResponse>().ProducesProblem(StatusCodes.Status400BadRequest)
            .WithSummary("Used by a new instance: trade a join code for a member credential and the full config");

        var memberGroup = syncGroup.MapGroup("").RequireAuthorization(AuthSetup.MemberOnlyPolicy);

        memberGroup.MapPost("/follow", async (FollowRequest request, HttpContext http, GroupKeeper keeper) =>
            Results.Ok(await keeper.HandleFollowAsync(Guid.Parse(http.User.FindFirstValue(SkjoldClaims.InstanceId)!), request)))
            .Produces<FollowResponse>()
            .WithSummary("Used by members: \"follow me\" from a (new) primary. The answer says whether this instance follows it.");

        // Only the current primary serves snapshots and streams; a replica or a replaced primary sends members away.
        var memberOnly = memberGroup.MapGroup("").AddEndpointFilter(async (context, next) =>
        {
            var config = context.HttpContext.RequestServices.GetRequiredService<ConfigStore>();
            if (config.Local.Role != InstanceRole.Primary || config.Superseded is not null)
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Not the primary",
                    detail: $"{config.Local.Name} isn't the primary of the group right now.");
            return await next(context);
        });

        memberOnly.MapGet("/snapshot", async (HttpContext http, MemberStore members, SyncHub hub) =>
        {
            var snapshot = hub.Snapshot();
            var id = await SeenAsync(http, members, hub);
            hub.Touch(id);
            http.Response.Headers.ETag = snapshot.ETag;
            if (http.Request.Headers.IfNoneMatch.ToString() != snapshot.ETag)
                return Results.Ok(snapshot);
            hub.Applied(id, snapshot.Version); // it has this version already (see /events)
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }).Produces<ConfigSnapshot>().Produces(StatusCodes.Status304NotModified)
            .WithSummary("The full synced configuration, for members of the group. Supports If-None-Match.");

        memberOnly.MapGet("/events", async (HttpContext http, MemberStore members, SyncHub hub, TimeProvider time,
            CancellationToken cancellationToken) =>
        {
            var id = await SeenAsync(http, members, hub);
            var connection = hub.Connect(id, RemoteAddress(http), ClockOffset(http, time));
            try
            {
                http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();
                http.Response.ContentType = "text/event-stream";
                http.Response.Headers.CacheControl = "no-cache";

                // Catch up first: the member says which version it has (Last-Event-ID).
                var json = hub.SnapshotJson(out var etag, out var version);
                if (http.Request.Headers["Last-Event-ID"].ToString() != etag)
                    await WriteEventAsync(http, "config", json, etag, cancellationToken);
                else
                    // Already up to date, so nothing is sent and the member won't confirm it. Note it here:
                    // after a restart this instance would otherwise show the member as catching up for good.
                    hub.Applied(id, version);
                await WriteEventAsync(http, "ping", time.GetUtcNow().ToUnixTimeMilliseconds().ToString(), null, cancellationToken);

                Task<bool>? pending = null;
                while (!cancellationToken.IsCancellationRequested)
                {
                    pending ??= connection.Events.WaitToReadAsync(cancellationToken).AsTask();
                    var heartbeat = Task.Delay(SyncHub.HeartbeatInterval, time, cancellationToken);
                    if (await Task.WhenAny(pending, heartbeat) == pending)
                    {
                        if (!await pending)
                            break; // closed: the member was removed or opened a newer stream
                        pending = null;
                        while (connection.Events.TryRead(out var e))
                            await WriteEventAsync(http, "config", e.SnapshotJson, e.ETag, cancellationToken);
                    }
                    else
                    {
                        hub.Touch(id);
                        await WriteEventAsync(http, "ping", time.GetUtcNow().ToUnixTimeMilliseconds().ToString(), null, cancellationToken);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // The member went away.
            }
            finally
            {
                hub.Disconnect(connection);
            }

            return Results.Empty;
        }).ExcludeFromDescription();

        memberOnly.MapPost("/ack", async (SyncAck ack, HttpContext http, MemberStore members, SyncHub hub, TimeProvider time) =>
        {
            var id = await SeenAsync(http, members, hub);
            hub.Applied(id, ack.Version, RemoteAddress(http),
                ack.SentAt is { } sent ? sent - time.GetUtcNow().ToUnixTimeMilliseconds() : null);
            return Results.NoContent();
        }).WithSummary("Used by members: the config version they now run");

        memberOnly.MapDelete("/membership", async (HttpContext http, MemberStore members, SyncHub hub, EventLog events) =>
        {
            var id = Guid.Parse(http.User.FindFirstValue(SkjoldClaims.InstanceId)!);
            var name = members.Members.FirstOrDefault(m => m.InstanceId == id)?.Name;
            await members.RemoveAsync(id);
            hub.Forget(id);
            events.Ended(GroupKeeper.OfflineKey(id));
            events.Info("Group", $"{name} left the group.");
            return Results.NoContent();
        }).WithSummary("Used by a member that leaves the group");
    }

    /// <summary>A JSON body that may be left out entirely (a declared body would make routing require a Content-Type).</summary>
    private static async Task<T?> OptionalBodyAsync<T>(HttpContext http) where T : class
    {
        if (http.Request.ContentLength is 0 or null && !http.Request.Headers.TransferEncoding.Any())
            return null;
        try
        {
            return await http.Request.ReadFromJsonAsync<T>(http.RequestAborted);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>"192.168.1.2" → "http://192.168.1.2". Returns null when it isn't a usable http(s) address.</summary>
    private const string AddressHint = "Enter the primary's address, for example 192.168.1.2 or https://192.168.1.2:9443";
    private const string PlainHttpHint = "Instances join each other over HTTPS only. Use the https address shown next to the join code.";

    /// <summary>With HTTPS on, instances only join over HTTPS (pinned). Plain http:// is for development and tests.</summary>
    private static bool PlainHttpRefused(string url, InstanceAddress addresses) =>
        addresses.HttpsPort is not null && url.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

    /// <summary>Joining replaces this instance's settings: anonymous only on a fresh instance (like setup), then an admin session.</summary>
    private static IResult? CanJoin(HttpContext http, ConfigStore config, AuthStore auth, MemberStore members)
    {
        var user = http.User;
        if (auth.HasPassword && user.FindFirstValue(SkjoldClaims.Method) != SkjoldClaims.Session)
            return Results.Problem(statusCode: user.Identity?.IsAuthenticated == true ? 403 : 401, title: "Log in first",
                detail: "Joining replaces this instance's settings, so it needs an admin session.");
        if (config.Local.Role == InstanceRole.Replica)
            return ApiExtensions.Conflict("This instance already belongs to a group. Leave it first.");
        if (members.Members.Count > 0)
            return ApiExtensions.Conflict("Other instances have joined this one. Remove them before joining another group.");
        return null;
    }

    private static IReadOnlyList<MemberInfo> Members(MemberStore members, SyncHub hub) =>
        members.Members.Select(m =>
        {
            var seen = hub.Get(m.InstanceId);
            return new MemberInfo(m.InstanceId, m.Name, m.Url, m.JoinedAt, seen?.RemoteAddress, seen?.Connected ?? false,
                seen?.AppliedVersion, seen?.LastSeen, seen?.ClockOffsetMs);
        }).ToList();

    /// <summary>Keeps the member's name and address current (sent with every sync request) and returns its id.</summary>
    private static async Task<Guid> SeenAsync(HttpContext http, MemberStore members, SyncHub hub)
    {
        var headers = http.Request.Headers;
        var id = Guid.Parse(http.User.FindFirstValue(SkjoldClaims.InstanceId)!);
        var name = Uri.UnescapeDataString(headers[SyncService.InstanceNameHeader].ToString()) is { Length: > 0 and <= 64 } n ? n : null;
        var url = ApiExtensions.IsHttpUrl(headers[SyncService.InstanceUrlHeader]) ? headers[SyncService.InstanceUrlHeader].ToString() : null;
        if (name is not null)
            await members.UpdateAsync(id, name, url);
        return id;
    }

    private static string? RemoteAddress(HttpContext http) =>
        http.Connection.RemoteIpAddress is { IsIPv4MappedToIPv6: true } mapped ? mapped.MapToIPv4().ToString() : http.Connection.RemoteIpAddress?.ToString();

    /// <summary>The member's clock minus ours, from the time it sent with the request (a LAN round trip is negligible).</summary>
    private static double? ClockOffset(HttpContext http, TimeProvider time) =>
        long.TryParse(http.Request.Headers[SyncService.TimeHeader], out var sent) ? sent - time.GetUtcNow().ToUnixTimeMilliseconds() : null;

    private static async Task WriteEventAsync(HttpContext http, string type, string data, string? id, CancellationToken cancellationToken)
    {
        var text = id is null ? $"event: {type}\ndata: {data}\n\n" : $"event: {type}\nid: {id}\ndata: {data}\n\n";
        await http.Response.WriteAsync(text, cancellationToken);
        await http.Response.Body.FlushAsync(cancellationToken);
    }

    private static InstanceResponse ToResponse(ConfigStore config, SyncService sync)
    {
        var local = config.Local;
        return new InstanceResponse(config.InstanceId, local.Name, local.Role, local.PrimaryUrl, local.PublicUrl,
            local.QueryLogRetentionDays, config.Version, sync.Status, config.Term, config.Superseded, local.MaxConcurrentQueries,
            sync.CertificateFingerprint);
    }
}
