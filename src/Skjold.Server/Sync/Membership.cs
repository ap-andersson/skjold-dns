using System.Collections.Concurrent;
using System.Security.Cryptography;
using Skjold.Server.Auth;
using Dapper;
using Skjold.Server.Data;
using Skjold.Server.Services;

namespace Skjold.Server.Sync;

/// <summary>An instance that joined this primary.</summary>
/// <param name="Fingerprint">Its HTTPS certificate's SHA-256, pinned when talking to it. Null for instances from before HTTPS.</param>
public sealed record Member(Guid InstanceId, string Name, string? Url, DateTimeOffset JoinedAt, string? Fingerprint = null);

/// <summary>
/// Every instance of the group, each with its own credential (only a SHA-256 of the secret is kept). Kept by the
/// primary and copied to every member, so after a promotion any instance can check the others. The primary has
/// an entry too. Changes on the primary bump the config version, so members get the new list.
/// </summary>
public sealed class MemberStore(Database database, TimeProvider time, ConfigStore config, ServerCertificate certificate)
{
    public const string CredentialPrefix = "skm_";

    private readonly SemaphoreSlim _lock = new(1, 1);
    private volatile IReadOnlyList<StoredMember> _members = [];

    /// <summary>All entries, including this instance's own.</summary>
    public IReadOnlyList<Member> All => _members.Select(m => m.Member).ToList();

    /// <summary>The other instances of the group.</summary>
    public IReadOnlyList<Member> Members => _members.Where(m => m.Member.InstanceId != config.InstanceId).Select(m => m.Member).ToList();

    /// <summary>For the snapshot. This instance's own entry carries its current name and address.</summary>
    public IReadOnlyList<SyncedMember> Export() =>
        _members.Select(m => m.Member.InstanceId == config.InstanceId
                ? new SyncedMember(m.Member.InstanceId, config.Local.Name, config.Local.PublicUrl, m.SecretHash, m.Member.JoinedAt,
                    certificate.Fingerprint)
                : new SyncedMember(m.Member.InstanceId, m.Member.Name, m.Member.Url, m.SecretHash, m.Member.JoinedAt, m.Member.Fingerprint))
            .ToList();

    /// <summary>On a primary: makes sure it has a member entry and credential of its own (to become a replica later).</summary>
    public async Task EnsureSelfAsync()
    {
        if (config.MemberCredential is not null && _members.Any(m => m.Member.InstanceId == config.InstanceId))
            return;
        var credential = await AddAsync(config.InstanceId, config.Local.Name, config.Local.PublicUrl, certificate.Fingerprint);
        await config.SetMemberCredentialAsync(credential);
    }

    /// <summary>On a replica: the primary's list replaces ours (no version bump).</summary>
    public Task ReplaceAllAsync(IReadOnlyList<SyncedMember> members) => WriteAsync(async connection =>
    {
        await using var transaction = await connection.BeginTransactionAsync();
        await connection.ExecuteAsync("DELETE FROM members", transaction: transaction);
        foreach (var m in members)
        {
            await connection.ExecuteAsync(
                "INSERT INTO members (id, name, url, secret_hash, joined_at, fingerprint) VALUES (@id, @Name, @Url, @SecretHash, @joined, @Fingerprint)",
                new { id = m.InstanceId.ToString(), m.Name, m.Url, m.SecretHash, joined = m.JoinedAt.ToUnixTimeMilliseconds(), m.Fingerprint },
                transaction);
        }

        await transaction.CommitAsync();
    }, bump: false);

    /// <summary>Leaving the group: forget everyone.</summary>
    public Task ClearAsync() => WriteAsync(connection => connection.ExecuteAsync("DELETE FROM members"), bump: false);

    public async Task InitializeAsync()
    {
        await using var connection = await database.OpenConfigAsync();
        _members = await LoadAsync(connection);
    }

    /// <summary>Adds the instance (or gives it a new credential when it joins again) and returns the credential.</summary>
    public async Task<string> AddAsync(Guid instanceId, string name, string? url, string? fingerprint = null)
    {
        var secret = BearerSecret.New();
        await WriteAsync(connection => connection.ExecuteAsync(
            """
            INSERT INTO members (id, name, url, secret_hash, joined_at, fingerprint) VALUES (@id, @name, @url, @hash, @now, @fingerprint)
            ON CONFLICT (id) DO UPDATE SET name = excluded.name, url = excluded.url, secret_hash = excluded.secret_hash,
                joined_at = excluded.joined_at, fingerprint = excluded.fingerprint
            """,
            new
            {
                id = instanceId.ToString(), name, url, hash = BearerSecret.Hash(secret), now = time.GetUtcNow().ToUnixTimeMilliseconds(),
                fingerprint = ServerCertificate.Normalize(fingerprint),
            }));
        return $"{CredentialPrefix}{instanceId:N}.{secret}";
    }

    public async Task<bool> RemoveAsync(Guid instanceId)
    {
        if (_members.All(m => m.Member.InstanceId != instanceId))
            return false;
        await WriteAsync(connection => connection.ExecuteAsync("DELETE FROM members WHERE id = @id", new { id = instanceId.ToString() }));
        return true;
    }

    /// <summary>Keeps the stored name and address current (replicas send them with every sync).</summary>
    public Task UpdateAsync(Guid instanceId, string name, string? url)
    {
        var member = _members.FirstOrDefault(m => m.Member.InstanceId == instanceId);
        if (member is null || (member.Member.Name == name && member.Member.Url == url))
            return Task.CompletedTask;
        return WriteAsync(connection => connection.ExecuteAsync(
            "UPDATE members SET name = @name, url = @url WHERE id = @id", new { id = instanceId.ToString(), name, url }));
    }

    /// <summary>Checks a presented credential ("skm_id.secret"). Returns the member, or null.</summary>
    public Member? Validate(string presented)
    {
        if (!BearerSecret.TrySplit(presented, CredentialPrefix, out var idText, out var secret) || !Guid.TryParseExact(idText, "N", out var id))
            return null;
        var member = _members.FirstOrDefault(m => m.Member.InstanceId == id);
        return member is not null && BearerSecret.Matches(secret, member.SecretHash)
            ? member.Member
            : null;
    }

    private async Task WriteAsync(Func<Microsoft.Data.Sqlite.SqliteConnection, Task> write, bool bump = true)
    {
        await _lock.WaitAsync();
        try
        {
            await using var connection = await database.OpenConfigAsync();
            await write(connection);
            _members = await LoadAsync(connection);
        }
        finally
        {
            _lock.Release();
        }

        if (bump && config.Local.Role == InstanceRole.Primary)
            await config.BumpVersionAsync();
    }

    private static async Task<IReadOnlyList<StoredMember>> LoadAsync(Microsoft.Data.Sqlite.SqliteConnection connection) =>
        (await connection.QueryAsync<MemberRow>(
            "SELECT id, name, url, secret_hash AS SecretHash, joined_at AS JoinedAt, fingerprint FROM members ORDER BY name"))
        .Select(r => new StoredMember(
            new Member(Guid.Parse(r.Id), r.Name, r.Url, DateTimeOffset.FromUnixTimeMilliseconds(r.JoinedAt), r.Fingerprint), r.SecretHash))
        .ToArray();

    private sealed record StoredMember(Member Member, byte[] SecretHash);

    private sealed class MemberRow
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Url { get; set; }
        public byte[] SecretHash { get; set; } = [];
        public long JoinedAt { get; set; }
        public string? Fingerprint { get; set; }
    }
}

/// <summary>
/// On the primary: short-lived, single-use codes that let a new instance join. Kept in memory only.
/// </summary>
public sealed class JoinCodes(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    /// <summary>No 0/O, 1/I/L: easy to read aloud and type.</summary>
    private const string Alphabet = "23456789ABCDEFGHJKMNPQRSTUVWXYZ";
    private const int Length = 12;

    private readonly ConcurrentDictionary<string, DateTimeOffset> _codes = new();

    /// <summary>Returns the code formatted for people (XXXX-XXXX-XXXX) and when it expires.</summary>
    public (string Code, DateTimeOffset ExpiresAt) Create()
    {
        Prune();
        var chars = new char[Length];
        for (var i = 0; i < Length; i++)
            chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        var code = new string(chars);
        var expires = time.GetUtcNow() + Lifetime;
        _codes[code] = expires;
        return ($"{code[..4]}-{code[4..8]}-{code[8..]}", expires);
    }

    /// <summary>Uses up the code. True when it existed and hadn't expired.</summary>
    public bool TryUse(string? presented)
    {
        var code = Normalize(presented);
        return code.Length == Length && _codes.TryRemove(code, out var expires) && expires > time.GetUtcNow();
    }

    public static string Normalize(string? presented) =>
        new string((presented ?? "").Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    private void Prune()
    {
        var now = time.GetUtcNow();
        foreach (var (code, expires) in _codes)
            if (expires <= now)
                _codes.TryRemove(code, out _);
    }
}
