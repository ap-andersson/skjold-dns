using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;
using Skjold.Server.Auth;
using Skjold.Server.Data;

namespace Skjold.Server.Sync;

/// <summary>Marks an endpoint that changes config shared by the group (see <see cref="GroupWrites"/>).</summary>
public sealed class GroupWriteMetadata;

/// <summary>
/// Changes to the group's config, made on any instance:
/// - On a replica the request is relayed to the primary as is (authenticated with the member credential, on behalf
///   of the local caller), and the primary's answer is passed back once this instance runs the change.
/// - On the primary the change is made, pushed to all members, and the response waits (up to 2 s) until the
///   connected members confirm it. The <see cref="SyncHub.PropagationHeader"/> header says which instances run it.
/// </summary>
public static class GroupWrites
{
    /// <summary>On a relayed request: "Session" or "ApiKey", how the caller authenticated on the replica.</summary>
    public const string RelayedForHeader = "X-Skjold-Relayed-For";

    private static readonly string[] PassedBackHeaders = ["Location", "Retry-After", SyncHub.PropagationHeader];

    public static IApplicationBuilder UseGroupWrites(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<GroupWriteMetadata>() is null)
        {
            await next();
            return;
        }

        var services = context.RequestServices;
        var config = services.GetRequiredService<ConfigStore>();
        if (config.Local.Role == InstanceRole.Replica)
        {
            await RelayAsync(context, config, services.GetRequiredService<SyncService>(), services.GetRequiredService<AuthStore>(),
                services.GetRequiredService<IHttpClientFactory>(), services.GetRequiredService<ILogger<SyncService>>());
            return;
        }

        if (config.Superseded is { } superseded)
        {
            await Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Another instance is the primary",
                detail: $"{superseded.Name} took over while this instance was away. Rejoin as a replica (Instances page) to make changes again, or make them on {superseded.Name}.")
                .ExecuteAsync(context);
            return;
        }

        var before = config.Version;
        var hub = services.GetRequiredService<SyncHub>();
        var members = services.GetRequiredService<MemberStore>();
        var json = services.GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;
        context.Response.OnStarting(async () =>
        {
            if (context.Response.StatusCode < 300 && config.Version != before && members.Members.Count > 0)
            {
                var result = await hub.WaitForAsync(config.Version, SyncHub.PropagationWait, context.RequestAborted);
                context.Response.Headers[SyncHub.PropagationHeader] = JsonSerializer.Serialize(result, json);
            }
        });
        await next();
    });

    private static async Task RelayAsync(HttpContext context, ConfigStore config, SyncService sync, AuthStore auth,
        IHttpClientFactory httpClientFactory, ILogger logger)
    {
        var request = context.Request;
        var primaryName = sync.Status.PrimaryName ?? "the primary";
        var stampBefore = auth.Stamp;

        using var relayed = sync.PrimaryRequest(new HttpMethod(request.Method), request.Path + request.QueryString);
        relayed.Headers.Add(RelayedForHeader,
            context.User.FindFirstValue(SkjoldClaims.Method) == SkjoldClaims.Session ? SkjoldClaims.Session : SkjoldClaims.ApiKey);
        if (request.ContentLength > 0 || request.Headers.TransferEncoding.Count > 0)
        {
            var body = new MemoryStream();
            await request.Body.CopyToAsync(body, context.RequestAborted);
            body.Position = 0;
            relayed.Content = new StreamContent(body);
            if (request.ContentType is { } contentType)
                relayed.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        }

        HttpResponseMessage response;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            timeout.CancelAfter(SyncService.RequestTimeout);
            response = await httpClientFactory.CreateClient(SyncService.HttpClientName).SendAsync(relayed, timeout.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !context.RequestAborted.IsCancellationRequested)
        {
            logger.LogWarning("Couldn't pass a change on to the primary: {Message}", ex.Message);
            await Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Primary unreachable",
                detail: $"Changes are made on {primaryName}, and it can't be reached right now. DNS keeps working here with the current settings. Try again when it's back.")
                .ExecuteAsync(context);
            return;
        }

        using (response)
        {
            if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized)
            {
                await Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Not part of the group",
                    detail: $"{primaryName} no longer accepts this instance, so it can't pass changes on. Leave the group or join again.")
                    .ExecuteAsync(context);
                return;
            }

            var content = await response.Content.ReadAsByteArrayAsync(context.RequestAborted);

            // Answer once this instance runs the change too, so the UI shows it right away.
            if (response.IsSuccessStatusCode)
            {
                var version = PropagatedVersion(response);
                if (version is not null)
                    await sync.EnsureVersionAsync(version.Value, context.RequestAborted);

                // A password change on the primary ends sessions everywhere; keep the one that made it.
                if (auth.Stamp != stampBefore && context.User.FindFirstValue(SkjoldClaims.Method) == SkjoldClaims.Session && auth.HasPassword)
                {
                    await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, AuthSetup.SessionPrincipal(auth.Stamp),
                        new AuthenticationProperties { IsPersistent = true });
                }
            }

            context.Response.StatusCode = (int)response.StatusCode;
            foreach (var name in PassedBackHeaders)
            {
                if (response.Headers.TryGetValues(name, out var values))
                    context.Response.Headers[name] = values.ToArray();
            }

            if (response.Content.Headers.ContentType is { } type)
                context.Response.ContentType = type.ToString();
            if (content.Length > 0)
                await context.Response.Body.WriteAsync(content, context.RequestAborted);
        }
    }

    private static long? PropagatedVersion(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues(SyncHub.PropagationHeader, out var values))
            return null;
        try
        {
            using var document = JsonDocument.Parse(values.First());
            return document.RootElement.GetProperty("version").GetInt64();
        }
        catch (Exception)
        {
            return null;
        }
    }
}
