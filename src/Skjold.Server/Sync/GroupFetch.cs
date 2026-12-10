using System.Net;
using Microsoft.Extensions.Options;
using Skjold.Server.Data;

namespace Skjold.Server.Sync;

/// <summary>
/// Asks another instance of the group for something (its stats, its event log) with this instance's member
/// credential. Never throws for the usual trouble: the error says in words why there's no answer.
/// </summary>
public sealed class GroupFetch(
    ConfigStore config, SyncService sync, IHttpClientFactory httpClientFactory,
    IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> jsonOptions, ILogger<GroupFetch> logger)
{
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(4);

    /// <param name="feature">For an instance too old to have the endpoint: "combined stats", "a shared log".</param>
    public async Task<(T? Value, string? Error)> GetAsync<T>(Member member, string pathAndQuery, string feature, CancellationToken ct)
        where T : class
    {
        if (member.Url is null)
            return (null, "Its address isn't known");
        if (config.MemberCredential is null)
            return (null, "This instance has no group credential");

        using var request = sync.MemberRequest(member.Url, HttpMethod.Get, pathAndQuery);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);
        try
        {
            using var response = await httpClientFactory.CreateClient(SyncService.HttpClientName).SendAsync(request, timeout.Token);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return (null, "It doesn't accept this instance (removed from the group?)");
            if (response.StatusCode == HttpStatusCode.NotFound)
                return (null, $"It runs an older version without {feature}");
            if (!response.IsSuccessStatusCode)
                return (null, $"It answered {(int)response.StatusCode}");
            var value = await response.Content.ReadFromJsonAsync<T>(jsonOptions.Value.SerializerOptions, timeout.Token);
            return value is null ? (null, "It sent an empty answer") : (value, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, "It didn't answer in time");
        }
        catch (HttpRequestException e)
        {
            logger.LogDebug(e, "Request to {Member} failed", member.Name);
            return (null, CertificatePins.IsRefusedCertificate(e) ? "Its certificate isn't the one the group knows" : "Can't reach it");
        }
        catch (System.Text.Json.JsonException)
        {
            return (null, "It sent an answer this instance doesn't understand");
        }
    }
}
