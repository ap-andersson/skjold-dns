using Skjold.Dns.Filtering;
using Skjold.Dns.Server;
using Skjold.Server.Data;
using Skjold.Server.Sync;

namespace Skjold.Server.Api;

public sealed record StatusResponse(
    string AppVersion, DateTimeOffset StartedAt, InstanceSummary Instance, BlockingStatus Blocking, FilterStatus Filter,
    bool AdlistsUpdating, long QueryLogDropped, DnsListenerStatus Dns, CacheStatus Cache, int LocalRecords);

/// <summary>The response cache since this instance started (each instance has its own cache).</summary>
public sealed record CacheStatus(bool Enabled, int Entries, int MaxEntries, long Hits, long Misses, double HitRate, long Evictions,
    bool Prefetch, long Prefetches);

public sealed record LocalRecordInput(string Name, string Address, bool Enabled = true, string? Comment = null);

public sealed record InstanceSummary(Guid Id, string Name, InstanceRole Role, long ConfigVersion);

public sealed record BlockingStatus(bool Active, bool Enabled, DateTimeOffset? DisabledUntil);

public sealed record FilterStatus(int BlockedDomains, int EnabledLists, int EnabledRules, DateTimeOffset? LastBuild, double LastBuildMs);

public sealed record DnsListenerStatus(bool Listening, int? Port);

public sealed record BlockingRequest(bool Enabled, int? DurationSeconds);

public sealed record AdlistInput(string Url, string? Name, ListType Type = ListType.Block, bool Enabled = true);

public sealed record AdlistResponse(
    long Id, string Url, string? Name, ListType Type, bool Enabled, DateTimeOffset AddedAt, AdlistState? State);

public sealed record RuleInput(ListType Type, RuleMatch Match, string Value, bool Enabled = true, string? Comment = null);

public sealed record CheckMatch(FilterAction Action, FilterSource Source, long SourceId, string? SourceName);

public sealed record CheckResponse(string Domain, FilterAction Decision, bool BlockingActive, IReadOnlyList<CheckMatch> Matches);

public sealed record InstanceResponse(
    Guid Id, string Name, InstanceRole Role, string? PrimaryUrl, string? PublicUrl,
    int QueryLogRetentionDays, long ConfigVersion, SyncStatus Sync, long Term, SupersededInfo? Superseded,
    int MaxConcurrentQueries, string CertificateFingerprint);

/// <summary><see cref="OwnAddress"/>: the address this instance was opened at, used if it has none yet.</summary>
public sealed record PromoteInput(string? OwnAddress = null);

/// <param name="MaxConcurrentQueries">Most DNS queries handled at once: 512, 1024, 2048 or 4096. Left out: unchanged.</param>
public sealed record InstanceInput(string Name, string? PublicUrl, int QueryLogRetentionDays = 7, int? MaxConcurrentQueries = null);

/// <summary>An instance that joined this primary. Last seen, address and config come from its syncs since this instance started.</summary>
public sealed record MemberInfo(
    Guid InstanceId, string Name, string? Url, DateTimeOffset JoinedAt, string? RemoteAddress, bool Connected, long? AppliedVersion,
    DateTimeOffset? LastSeen, double? ClockOffsetMs);

/// <summary>From a member: the config version it now runs, and its clock (unix ms) when it sent this.</summary>
public sealed record SyncAck(long Version, long? SentAt = null);

public sealed record InstancesResponse(InstanceResponse Self, IReadOnlyList<MemberInfo> Members);

/// <summary>
/// Join a group. <see cref="PrimaryAddress"/> may leave out https://. <see cref="OwnAddress"/> is how this instance is
/// reached (the UI sends the address it was opened at; a name is swapped for the IP). <see cref="Fingerprint"/>: the
/// primary's certificate as the user confirmed it (from /api/join/check); needed for an https address.
/// </summary>
public sealed record JoinInput(string PrimaryAddress, string Code, string? Name = null, string? OwnAddress = null, string? Fingerprint = null);

public sealed record JoinCheckInput(string PrimaryAddress);

/// <summary>The address as it will be used, and the certificate found there (null: plain http, nothing to compare).</summary>
public sealed record JoinCheckResponse(string PrimaryAddress, string? Fingerprint);

/// <summary><see cref="OwnAddress"/>: the address this instance was opened at, remembered if none is set.</summary>
public sealed record JoinCodeInput(string? OwnAddress = null);

/// <summary>A new join code, the address to enter on the new instance, and the certificate fingerprint it should see.</summary>
public sealed record JoinCodeResponse(string Code, DateTimeOffset ExpiresAt, string? PrimaryAddress, string Fingerprint);

/// <summary><see cref="PrimaryNotified"/> is false when the primary couldn't be reached; remove the instance there yourself.</summary>
public sealed record LeaveResponse(bool PrimaryNotified, InstanceResponse Instance);

public sealed record LogCleanupInput(LogCleanupKind Kind);
