using Skjold.Server.Services;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Skjold.Server.Auth;
using Skjold.Server.Data;

namespace Skjold.Server.Sync;

/// <summary>
/// A replica's view of its primary. <see cref="Connected"/>: the live event stream is open. <see cref="ClockOffsetMs"/>:
/// this instance's clock minus the primary's.
/// </summary>
public sealed record SyncStatus(
    DateTimeOffset? LastAttempt, DateTimeOffset? LastSuccess, DateTimeOffset? LastChange, string? LastError,
    string? PrimaryName, Guid? PrimaryInstanceId, long? PrimaryVersion, bool Removed = false, bool Connected = false,
    double? ClockOffsetMs = null);

/// <summary>What a new instance sends to the primary's join endpoint.</summary>
/// <param name="Fingerprint">The joining instance's HTTPS certificate fingerprint, pinned by the others.</param>
public sealed record JoinRequest(string Code, Guid InstanceId, string Name, string? Url, string? Fingerprint = null);

/// <summary>The primary's answer: a credential for this instance and everything to copy.</summary>
public sealed record JoinResponse(string Credential, ConfigSnapshot Snapshot);

/// <summary>Joining failed; <see cref="Message"/> is meant for the person joining.</summary>
public sealed class JoinException(string message, int statusCode) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>
/// On a replica: keeps a live event stream to the primary, applies every config it pushes, and confirms the
/// version it runs. Reconnects with backoff; on reconnect the primary sends whatever was missed. Also does the
/// replica's side of joining and leaving, and polls when asked ("Sync now"). Does nothing on a primary.
/// </summary>
public sealed class SyncService(
    ConfigStore config, AuthStore auth, MemberStore members, QueryLogCleaner cleaner, IHttpClientFactory httpClientFactory, TimeProvider time,
    CertificatePins pins, ServerCertificate certificate, EventLog events,
    IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> jsonOptions, ILogger<SyncService> logger)
    : BackgroundService
{
    public const string HttpClientName = "sync";

    /// <summary>This instance's HTTPS certificate fingerprint, shown so people can compare it.</summary>
    public string CertificateFingerprint => certificate.Fingerprint;
    public const string InstanceNameHeader = "X-Skjold-Instance-Name";
    public const string InstanceUrlHeader = "X-Skjold-Instance-Url";
    /// <summary>The sender's clock (unix ms), for measuring clock offsets between instances.</summary>
    public const string TimeHeader = "X-Skjold-Time";

    /// <summary>No event (heartbeats come every 15 s) for this long means the stream is dead.</summary>
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan MinBackoff = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RemovedRetry = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _wake = new(0);
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private CancellationTokenSource? _stream;

    public SyncStatus Status { get; private set; } = new(null, null, null, null, null, null, null);

    public void SyncNow() => _wake.Release();

    /// <summary>The primary changed (or this instance became it): drop the stream and start over.</summary>
    public void Restart()
    {
        _stream?.Cancel();
        SyncNow();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        config.Changed += change =>
        {
            if ((change & ConfigChange.Local) != 0)
                SyncNow();
        };

        var backoff = MinBackoff;
        while (!stoppingToken.IsCancellationRequested)
        {
            if (!IsReplica)
            {
                await WaitAsync(RemovedRetry, stoppingToken);
                continue;
            }

            using (var stream = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
            {
                _stream = stream;
                try
                {
                    if (await RunStreamAsync(stream.Token))
                        backoff = MinBackoff;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (OperationCanceledException) when (stream.IsCancellationRequested)
                {
                    // Left the group (or joined another); the loop picks up the new state.
                    continue;
                }
                catch (Exception ex)
                {
                    var message = ex is OperationCanceledException ? "No heartbeat from the primary for 45 seconds" : CertificatePins.Describe(ex);
                    logger.LogWarning("Live sync with the primary {Url} stopped: {Message}", config.Local.PrimaryUrl, message);
                    PrimaryUnreachable(message);
                    Status = Status with { LastAttempt = time.GetUtcNow(), LastError = message };
                }
                finally
                {
                    _stream = null;
                    Status = Status with { Connected = false };
                }
            }

            await WaitAsync(Status.Removed ? RemovedRetry : backoff, stoppingToken);
            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
        }
    }

    private async Task WaitAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await _wake.WaitAsync(delay, cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private bool IsReplica =>
        config.Local.Role == InstanceRole.Replica && !string.IsNullOrWhiteSpace(config.Local.PrimaryUrl) && config.MemberCredential is not null;

    /// <summary>
    /// Opens the event stream and applies what arrives until it ends. Returns false when the primary refused
    /// this instance; throws when the connection fails.
    /// </summary>
    private async Task<bool> RunStreamAsync(CancellationToken cancellationToken)
    {
        using var request = PrimaryRequest(HttpMethod.Get, "api/sync/events");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (config.AppliedSnapshotETag is { } etag)
            request.Headers.TryAddWithoutValidation("Last-Event-ID", etag);

        HttpResponseMessage response;
        using (var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            connect.CancelAfter(RequestTimeout);
            response = await httpClientFactory.CreateClient(HttpClientName)
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, connect.Token);
        }

        using (response)
        {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                MarkRemoved();
                return false;
            }

            response.EnsureSuccessStatusCode();
            await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            watchdog.CancelAfter(IdleTimeout);
            logger.LogInformation("Live sync with the primary {Url} connected", config.Local.PrimaryUrl);
            PrimaryReachable();

            await foreach (var item in System.Net.ServerSentEvents.SseParser.Create(body).EnumerateAsync(watchdog.Token))
            {
                watchdog.CancelAfter(IdleTimeout);
                var now = time.GetUtcNow();
                if (item.EventType == "ping" && long.TryParse(item.Data, out var primaryMs))
                {
                    Status = Status with
                    {
                        Connected = true, LastAttempt = now, LastSuccess = now, LastError = null, Removed = false,
                        ClockOffsetMs = now.ToUnixTimeMilliseconds() - primaryMs,
                    };
                }
                else if (item.EventType == "config")
                {
                    var snapshot = JsonSerializer.Deserialize<ConfigSnapshot>(item.Data, jsonOptions.Value.SerializerOptions)
                                   ?? throw new InvalidDataException("Empty snapshot");
                    await _syncLock.WaitAsync(cancellationToken);
                    try
                    {
                        if (snapshot.ETag != config.AppliedSnapshotETag)
                        {
                            await ApplyAsync(snapshot);
                            logger.LogInformation("Applied config version {Version} pushed by {Primary}", snapshot.Version, snapshot.InstanceName);
                        }
                    }
                    finally
                    {
                        _syncLock.Release();
                    }

                    Status = Status with
                    {
                        Connected = true, LastAttempt = now, LastSuccess = now, LastChange = now, LastError = null, Removed = false,
                        PrimaryName = snapshot.InstanceName, PrimaryInstanceId = snapshot.InstanceId, PrimaryVersion = snapshot.Version,
                    };
                    await AckAsync(snapshot.Version, cancellationToken);
                }
            }
        }

        throw new HttpRequestException("The primary closed the connection");
    }

    /// <summary>Tells the primary which version this instance runs now. Best effort.</summary>
    private async Task AckAsync(long version, CancellationToken cancellationToken)
    {
        try
        {
            using var request = PrimaryRequest(HttpMethod.Post, "api/sync/ack");
            request.Content = JsonContent.Create(new Api.SyncAck(version, time.GetUtcNow().ToUnixTimeMilliseconds()),
                options: jsonOptions.Value.SerializerOptions);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RequestTimeout);
            using var response = await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, timeout.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug("Couldn't confirm version {Version} to the primary: {Message}", version, ex.Message);
        }
    }

    private void MarkRemoved() =>
        Status = Status with
        {
            LastAttempt = time.GetUtcNow(),
            LastError = "The primary no longer accepts this instance. It was probably removed there. Leave the group, or join again with a new code.",
            Removed = true,
            Connected = false,
        };

    /// <summary>Makes sure this instance runs at least <paramref name="version"/>, polling the primary if the push hasn't arrived.</summary>
    public async Task EnsureVersionAsync(long version, CancellationToken cancellationToken)
    {
        if (config.Version < version)
            await SyncOnceAsync(cancellationToken);
    }

    /// <summary>Polls the primary once. Returns true when something was applied.</summary>
    public async Task<bool> SyncOnceAsync(CancellationToken cancellationToken)
    {
        await _syncLock.WaitAsync(cancellationToken);
        var now = time.GetUtcNow();
        try
        {
            if (!IsReplica)
                return false;

            using var request = PrimaryRequest(HttpMethod.Get, "api/sync/snapshot");
            if (config.AppliedSnapshotETag is { } etag)
                request.Headers.TryAddWithoutValidation("If-None-Match", etag);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RequestTimeout);
            using var response = await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                Status = Status with { LastAttempt = now, LastSuccess = now, LastError = null, Removed = false };
                PrimaryReachable();
                return false;
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                MarkRemoved();
                return false;
            }

            response.EnsureSuccessStatusCode();
            var snapshot = await response.Content.ReadFromJsonAsync<ConfigSnapshot>(jsonOptions.Value.SerializerOptions, timeout.Token)
                           ?? throw new InvalidDataException("Empty snapshot");

            var changed = snapshot.ETag != config.AppliedSnapshotETag;
            if (changed)
            {
                await ApplyAsync(snapshot);
                logger.LogInformation("Applied config version {Version} from primary {Primary}", snapshot.Version, snapshot.InstanceName);
                await AckAsync(snapshot.Version, cancellationToken);
            }

            Status = Status with
            {
                LastAttempt = now, LastSuccess = now, LastChange = changed ? now : Status.LastChange, LastError = null, Removed = false,
                PrimaryName = snapshot.InstanceName, PrimaryInstanceId = snapshot.InstanceId, PrimaryVersion = snapshot.Version,
            };
            PrimaryReachable();
            return changed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Sync from primary {Url} failed: {Message}", config.Local.PrimaryUrl, CertificatePins.Describe(ex));
            PrimaryUnreachable(CertificatePins.Describe(ex));
            Status = Status with { LastAttempt = now, LastError = CertificatePins.Describe(ex) };
            return false;
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>
    /// Joins the group of the primary at <paramref name="primaryUrl"/> with a join code. Replaces this instance's
    /// config, password and API keys with the primary's. For an https:// primary, <paramref name="fingerprint"/> is the
    /// certificate the user confirmed: any other is refused.
    /// </summary>
    public async Task JoinAsync(string primaryUrl, string code, string name, string? ownUrl, string? fingerprint, CancellationToken cancellationToken)
    {
        await _syncLock.WaitAsync(cancellationToken);
        using var pinned = fingerprint is null ? null : pins.Expect(fingerprint);
        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(primaryUrl + "/"), "api/sync/join"))
            {
                Content = JsonContent.Create(new JoinRequest(code, config.InstanceId, name, ownUrl, certificate.Fingerprint), options: jsonOptions.Value.SerializerOptions),
            };
            request.Headers.Add(AuthSetup.CsrfHeader, "1");

            HttpResponseMessage response;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RequestTimeout);
            try
            {
                response = await client.SendAsync(request, timeout.Token);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                throw new JoinException(
                    CertificatePins.IsRefusedCertificate(ex)
                        ? $"{primaryUrl} showed a different certificate than the one you confirmed. Check the address and try again."
                        : $"Can't reach {primaryUrl}: {ex.Message}",
                    StatusCodes.Status502BadGateway);
            }

            using (response)
            {
                switch (response.StatusCode)
                {
                    case HttpStatusCode.BadRequest:
                        throw new JoinException("The primary didn't accept the code. It's wrong, already used, or older than 10 minutes.",
                            StatusCodes.Status400BadRequest);
                    case HttpStatusCode.TooManyRequests:
                        throw new JoinException("Too many wrong codes. Wait half a minute and try again.", StatusCodes.Status429TooManyRequests);
                    case HttpStatusCode.Conflict:
                        throw new JoinException(await ProblemDetail(response, cancellationToken) ?? "The primary refused the join.",
                            StatusCodes.Status409Conflict);
                    case HttpStatusCode.NotFound:
                        throw new JoinException($"{primaryUrl} doesn't look like a SkjoldDNS instance with joining (is it up to date?).",
                            StatusCodes.Status502BadGateway);
                }

                if (!response.IsSuccessStatusCode)
                    throw new JoinException($"The primary answered {(int)response.StatusCode} {response.ReasonPhrase}.", StatusCodes.Status502BadGateway);

                JoinResponse? joined;
                try
                {
                    joined = await response.Content.ReadFromJsonAsync<JoinResponse>(jsonOptions.Value.SerializerOptions, cancellationToken);
                }
                catch (System.Text.Json.JsonException)
                {
                    joined = null;
                }

                if (joined?.Snapshot.Auth is null)
                    throw new JoinException($"{primaryUrl} didn't answer like a SkjoldDNS primary.", StatusCodes.Status502BadGateway);

                // The group's earlier log cleanups were asked for before this instance joined: not for its log.
                await config.SetLogCleanupDoneAsync(joined.Snapshot.LogCleanups is [.., var last] ? last.Id : 0);
                await ApplyAsync(joined.Snapshot);
                _stream?.Cancel();
                await config.BecomeReplicaAsync(
                    config.Local with
                    {
                        Name = name, Role = InstanceRole.Replica, PrimaryUrl = primaryUrl, PrimaryId = joined.Snapshot.InstanceId,
                        PublicUrl = ownUrl ?? config.Local.PublicUrl,
                    },
                    joined.Credential);
                var now = time.GetUtcNow();
                Status = new SyncStatus(now, now, now, null, joined.Snapshot.InstanceName, joined.Snapshot.InstanceId, joined.Snapshot.Version);
                logger.LogInformation("Joined the group of {Primary} at {Url}", joined.Snapshot.InstanceName, primaryUrl);
                events.Info("Group", $"Joined the group of {joined.Snapshot.InstanceName} ({primaryUrl}). Settings, lists and the password now come from there.");
            }
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>Stops following the primary and keeps the copied config. Returns whether the primary was told.</summary>
    public async Task<bool> LeaveAsync(CancellationToken cancellationToken)
    {
        await _syncLock.WaitAsync(cancellationToken);
        try
        {
            var told = false;
            if (IsReplica)
            {
                try
                {
                    using var request = PrimaryRequest(HttpMethod.Delete, "api/sync/membership");
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(TimeSpan.FromSeconds(5));
                    using var response = await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, timeout.Token);
                    told = response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.Unauthorized;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning("Couldn't tell the primary that this instance leaves: {Message}", ex.Message);
                }
            }

            await config.BecomeStandaloneAsync();
            await members.ClearAsync();
            _stream?.Cancel();
            Status = new SyncStatus(null, null, null, null, null, null, null);
            logger.LogInformation("Left the group; this instance is now standalone");
            PrimaryReachable();
            events.Info("Group", told ? "Left the group; this instance is on its own now." : "Left the group; this instance is on its own now. The primary couldn't be told: remove this instance there.");
            return told;
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private async Task ApplyAsync(ConfigSnapshot snapshot)
    {
        // Auth first: the config write records the applied ETag, so a failure in between is retried.
        if (snapshot.Auth is { } synced)
            await auth.ApplyAsync(synced);
        if (snapshot.Group is { } group)
            await members.ReplaceAllAsync(group.Members);
        await config.ApplySnapshotAsync(snapshot);
        // A cleanup from the group runs before the change counts as applied here.
        await cleaner.RunPendingAsync();
    }

    /// <summary>How long the primary may be out of reach before the event log calls it an error (restarts take less).</summary>
    public static readonly TimeSpan UnreachableAfter = TimeSpan.FromMinutes(2);
    private const string UnreachableKey = "sync:primary-unreachable";
    private DateTimeOffset? _failingSince;

    private void PrimaryUnreachable(string message)
    {
        var now = time.GetUtcNow();
        _failingSince ??= now;
        if (now - _failingSince < UnreachableAfter)
            return;
        var name = Status.PrimaryName ?? config.Local.PrimaryUrl;
        events.Ongoing(UnreachableKey, EventLevel.Error, "Group",
            $"Can't reach the primary {name}: {message}. DNS keeps working with the last copy; changes made here fail until it's back.");
    }

    private void PrimaryReachable()
    {
        _failingSince = null;
        events.Ended(UnreachableKey);
    }

    /// <summary>A request to the primary, authenticated with this instance's member credential.</summary>
    public HttpRequestMessage PrimaryRequest(HttpMethod method, string pathAndQuery) =>
        MemberRequest(config.Local.PrimaryUrl!, method, pathAndQuery);

    /// <summary>A request to another instance of the group, authenticated with this instance's member credential.</summary>
    public HttpRequestMessage MemberRequest(string baseUrl, HttpMethod method, string pathAndQuery)
    {
        var local = config.Local;
        var request = new HttpRequestMessage(method, new Uri(new Uri(baseUrl.TrimEnd('/') + "/"), pathAndQuery.TrimStart('/')));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.MemberCredential);
        request.Headers.Add(TimeHeader, time.GetUtcNow().ToUnixTimeMilliseconds().ToString());
        request.Headers.Add(AuthSetup.CsrfHeader, "1");
        request.Headers.Add(InstanceNameHeader, Uri.EscapeDataString(local.Name));
        if (!string.IsNullOrWhiteSpace(local.PublicUrl))
            request.Headers.Add(InstanceUrlHeader, local.PublicUrl);
        return request;
    }

    private static async Task<string?> ProblemDetail(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var problem = await response.Content.ReadFromJsonAsync<Microsoft.AspNetCore.Mvc.ProblemDetails>(cancellationToken);
            return problem?.Detail;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
