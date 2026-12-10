using System.Net.Http.Json;
using Microsoft.Extensions.Options;
using Skjold.Server.Data;
using Skjold.Server.Services;

namespace Skjold.Server.Sync;

/// <summary>"Follow me": sent by a primary (or one being promoted) to the other members.</summary>
public sealed record FollowRequest(Guid PrimaryId, string Name, string Url, long Term, long Version, bool Handover = false);

public enum FollowOutcome
{
    /// <summary>The receiver follows the sender now (or already did).</summary>
    Following = 0,
    /// <summary>Handover refused: the receiver (the current primary) has changes the sender doesn't have yet.</summary>
    HasNewerChanges = 1,
    /// <summary>The receiver is a primary that was away: it noted the newer primary and asks its user.</summary>
    Noted = 2,
    /// <summary>The receiver knows a primary that outranks the sender; see <see cref="FollowResponse.Primary"/>.</summary>
    FollowsNewer = 3,
}

public sealed record PrimaryInfo(Guid Id, string Name, string? Url, long Term);

public sealed record FollowResponse(FollowOutcome Outcome, PrimaryInfo? Primary = null);

/// <summary><see cref="HandedOver"/>: the old primary was reachable and is a replica now.</summary>
public sealed record PromoteResult(bool HandedOver, string? OldPrimaryName);

public sealed class PromoteException(string message) : Exception(message);

/// <summary>
/// Who is the primary. Promotion (with a handover when the old primary is reachable), "follow me" messages,
/// rejoining after being replaced, and a loop on the primary that tells members which aren't connected to
/// follow it. A member that follows a newer primary answers with it, so a returning old primary learns it
/// was replaced; it then waits for its user (see <see cref="ConfigStore.Superseded"/>).
/// </summary>
public sealed class GroupKeeper(
    ConfigStore config, MemberStore members, SyncHub hub, SyncService sync, IHttpClientFactory httpClientFactory, TimeProvider time,
    IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> jsonOptions, ILogger<GroupKeeper> logger, EventLog events) : BackgroundService
{
    /// <summary>How long a member may be out of touch before the log says it's offline (restarts take less).</summary>
    public static readonly TimeSpan OfflineAfter = TimeSpan.FromMinutes(2);
    private readonly DateTimeOffset _started = time.GetUtcNow();

    public static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FollowTimeout = TimeSpan.FromSeconds(4);

    private readonly SemaphoreSlim _wake = new(0);
    private readonly SemaphoreSlim _lock = new(1, 1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                ReportOfflineMembers();
                await CheckMembersAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Checking the other instances failed: {Message}", ex.Message);
            }

            try
            {
                await _wake.WaitAsync(CheckInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// On a primary: a member that hasn't been in touch for <see cref="OfflineAfter"/> is a warning in the event log
    /// until it's back. Elsewhere there's nothing to report.
    /// </summary>
    public void ReportOfflineMembers()
    {
        var now = time.GetUtcNow();
        var primary = config.Local.Role == InstanceRole.Primary && config.Superseded is null;
        foreach (var member in members.Members)
        {
            var key = OfflineKey(member.InstanceId);
            var seen = hub.Get(member.InstanceId);
            var lastContact = seen?.Connected == true ? now : seen?.LastSeen ?? _started;
            if (!primary || now - lastContact < OfflineAfter)
                events.Ended(key);
            else if (!events.IsOngoing(key))
                events.Ongoing(key, EventLevel.Warning, "Group",
                    $"{member.Name} doesn't sync with this primary. DNS on it keeps working with its last copy; it catches up when it's back.");
        }
    }

    public static string OfflineKey(Guid id) => $"member-offline:{id}";

    /// <summary>
    /// On a primary: tells members that aren't connected to follow it. Learns about a newer primary from their
    /// answers. Returns the number of members asked.
    /// </summary>
    public async Task<int> CheckMembersAsync(CancellationToken cancellationToken)
    {
        if (config.Local.Role != InstanceRole.Primary || config.Superseded is not null || config.MemberCredential is null
            || config.Local.PublicUrl is null)
            return 0;

        var targets = members.Members.Where(m => m.Url is not null && hub.Get(m.InstanceId)?.Connected != true).ToList();
        if (targets.Count == 0)
            return 0;

        var request = new FollowRequest(config.InstanceId, config.Local.Name, config.Local.PublicUrl, config.Term, config.Version);
        var answers = await Task.WhenAll(targets.Select(m => SendFollowAsync(m.Url!, request, cancellationToken)));
        foreach (var answer in answers)
        {
            if (answer is { Outcome: FollowOutcome.FollowsNewer, Primary: { } newer }
                && ConfigStore.Outranks(newer.Term, newer.Id, config.Term, config.InstanceId) && config.Superseded is null)
            {
                logger.LogWarning("{Name} became the primary while this instance was away. Waiting for the user to rejoin.", newer.Name);
                events.Warning("Group", $"{newer.Name} became the primary while this instance was away. Open Instances to join it again.");
                await config.SetSupersededAsync(new SupersededInfo(newer.Id, newer.Name, newer.Url, newer.Term, time.GetUtcNow()));
                break;
            }
        }

        return targets.Count;
    }

    /// <summary>Makes this replica the primary. The old primary hands over if it can be reached.</summary>
    public async Task<PromoteResult> PromoteAsync(string? ownAddress, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            var local = config.Local;
            if (local.Role != InstanceRole.Replica)
                throw new PromoteException("This instance is already the primary.");
            if (local.PublicUrl is null)
            {
                if (ownAddress is null)
                    throw new PromoteException("Set this instance's address first, so the others can reach it.");
                await config.UpdateLocalAsync(local with { PublicUrl = ownAddress });
                local = config.Local;
            }

            var oldUrl = local.PrimaryUrl!;
            var oldName = sync.Status.PrimaryName ?? members.All.FirstOrDefault(m => m.InstanceId == local.PrimaryId)?.Name;
            var term = config.Term + 1;
            var handedOver = false;

            for (var attempt = 0; attempt < 3; attempt++)
            {
                await sync.SyncOnceAsync(cancellationToken); // catch up first; errors are only reported
                var answer = await SendFollowAsync(oldUrl,
                    new FollowRequest(config.InstanceId, local.Name, local.PublicUrl!, term, config.Version, Handover: true), cancellationToken);
                if (answer is null)
                    break; // unreachable: it asks its user when it comes back
                if (answer.Outcome == FollowOutcome.Following)
                {
                    handedOver = true;
                    break;
                }

                if (answer.Outcome == FollowOutcome.FollowsNewer && answer.Primary is { } newer)
                    throw new PromoteException($"{newer.Name} is already the primary. This instance follows it as soon as they connect.");
                if (answer.Outcome == FollowOutcome.Noted)
                    break;
                // HasNewerChanges: a change landed on the old primary meanwhile; catch up and ask again.
            }

            await config.BecomePrimaryAsync(term);
            await members.EnsureSelfAsync();
            sync.Restart();
            logger.LogInformation("This instance is now the primary (term {Term}); {Old} {How}", term, oldName ?? oldUrl,
                handedOver ? "handed over" : "couldn't be reached");
            events.Info("Group", handedOver
                ? $"This instance is now the primary; {oldName ?? oldUrl} handed over."
                : $"This instance is now the primary; {oldName ?? oldUrl} couldn't be reached and follows when it's back.");
            _wake.Release(); // tell the others now
            return new PromoteResult(handedOver, oldName);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Another member says "follow me". <paramref name="callerId"/> is the authenticated sender.</summary>
    public async Task<FollowResponse> HandleFollowAsync(Guid callerId, FollowRequest request)
    {
        await _lock.WaitAsync();
        try
        {
            var local = config.Local;
            var superseded = config.Superseded;
            var current = CurrentPrimary();

            if (local.Role == InstanceRole.Replica && local.PrimaryId == request.PrimaryId)
            {
                if (request.Term > config.Term || local.PrimaryUrl != request.Url)
                    await config.FollowAsync(request.Url, request.PrimaryId, Math.Max(request.Term, config.Term));
                sync.SyncNow(); // reconnect now, if the stream was waiting
                return new FollowResponse(FollowOutcome.Following);
            }

            if (current is not null && !ConfigStore.Outranks(request.Term, request.PrimaryId, current.Term, current.Id))
                return new FollowResponse(FollowOutcome.FollowsNewer, current);

            if (local.Role == InstanceRole.Replica)
            {
                logger.LogInformation("Following the new primary {Name} at {Url} (term {Term})", request.Name, request.Url, request.Term);
                events.Info("Group", $"{request.Name} is the primary now; this instance follows it.");
                await config.FollowAsync(request.Url, request.PrimaryId, request.Term);
                sync.Restart();
                return new FollowResponse(FollowOutcome.Following);
            }

            // This instance is a primary.
            if (request.Handover && superseded is null)
            {
                if (config.Version != request.Version)
                    return new FollowResponse(FollowOutcome.HasNewerChanges);
                logger.LogInformation("Handing over to {Name} at {Url}; this instance is a replica now", request.Name, request.Url);
                events.Info("Group", $"Handed over to {request.Name}; this instance is a replica now.");
                await members.EnsureSelfAsync();
                await config.FollowAsync(request.Url, request.PrimaryId, request.Term);
                sync.Restart();
                return new FollowResponse(FollowOutcome.Following);
            }

            if (superseded is null || ConfigStore.Outranks(request.Term, request.PrimaryId, superseded.Term, superseded.PrimaryId))
            {
                logger.LogWarning("{Name} became the primary while this instance was away. Waiting for the user to rejoin.", request.Name);
                events.Warning("Group", $"{request.Name} became the primary while this instance was away. Open Instances to join it again.");
                await config.SetSupersededAsync(new SupersededInfo(request.PrimaryId, request.Name, request.Url, request.Term, time.GetUtcNow()));
            }

            return new FollowResponse(FollowOutcome.Noted);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>On a replaced primary: become a replica of the instance that took over. Its config replaces ours.</summary>
    public async Task RejoinAsync()
    {
        await _lock.WaitAsync();
        try
        {
            if (config.Superseded is not { Url: not null } superseded)
                throw new PromoteException("No other instance has taken over.");
            if (config.MemberCredential is null)
                throw new PromoteException("This instance has no member credential. Join again with a code.");
            await config.FollowAsync(superseded.Url, superseded.PrimaryId, superseded.Term);
            sync.Restart();
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>The primary this instance knows about: itself, the one it follows, or the one that replaced it.</summary>
    private PrimaryInfo? CurrentPrimary()
    {
        if (config.Superseded is { } s)
            return new PrimaryInfo(s.PrimaryId, s.Name, s.Url, s.Term);
        var local = config.Local;
        if (local.Role == InstanceRole.Primary)
            return members.All.Count == 0 ? null : new PrimaryInfo(config.InstanceId, local.Name, local.PublicUrl, config.Term);
        if (local.PrimaryId is not { } id)
            return null;
        // Right after following a new primary, the sync status may still name the old one until its first message.
        var status = sync.Status;
        var name = (status.PrimaryInstanceId == id ? status.PrimaryName : null)
                   ?? members.All.FirstOrDefault(m => m.InstanceId == id)?.Name ?? id.ToString();
        return new PrimaryInfo(id, name, local.PrimaryUrl, config.Term);
    }

    private async Task<FollowResponse?> SendFollowAsync(string baseUrl, FollowRequest request, CancellationToken cancellationToken)
    {
        try
        {
            using var message = sync.MemberRequest(baseUrl, HttpMethod.Post, "api/sync/follow");
            message.Content = JsonContent.Create(request, options: jsonOptions.Value.SerializerOptions);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(FollowTimeout);
            using var response = await httpClientFactory.CreateClient(SyncService.HttpClientName).SendAsync(message, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogDebug("{Url} answered {Status} to follow", baseUrl, (int)response.StatusCode);
                return null;
            }

            return await response.Content.ReadFromJsonAsync<FollowResponse>(jsonOptions.Value.SerializerOptions, timeout.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException
                                   && !cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug("Couldn't reach {Url}: {Message}", baseUrl, ex.Message);
            return null;
        }
    }
}
