using System.Security.Cryptography;
using System.Text;
using Dapper;
using Skjold.Server.Data;

namespace Skjold.Server.Auth;

public enum ApiKeyAccess
{
    /// <summary>GET requests only: stats, query log, settings.</summary>
    Read = 0,
    /// <summary>Everything an API caller may do (not password or key management).</summary>
    Full = 1,
}

/// <summary>An API key as listed in the UI and API. The secret itself is never stored or shown again.</summary>
public sealed record ApiKeyInfo(string Id, string Name, ApiKeyAccess Access, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt);

/// <summary>The group's password and API keys, as the primary sends them to its members (hashes only).</summary>
public sealed record SyncedAuth(string? PasswordHash, string Stamp, IReadOnlyList<SyncedApiKey> Keys);

public sealed record SyncedApiKey(string Id, string Name, ApiKeyAccess Access, byte[] SecretHash, DateTimeOffset CreatedAt);

/// <summary>
/// The admin password hash, a "stamp" that changes with the password (to end other sessions), and API keys.
/// Kept in skjold.db; read once at start and cached. They belong to the group: a change bumps the config
/// version so replicas copy it.
/// </summary>
public sealed class AuthStore(Database database, TimeProvider time, ConfigStore config)
{
    public const string KeyPrefix = "skj_";
    private static readonly TimeSpan LastUsedResolution = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private volatile State _state = new(null, "", []);

    public bool HasPassword => _state.PasswordHash is not null;

    /// <summary>Changes whenever the password is set, changed or cleared. Sessions carry it and die when it changes.</summary>
    public string Stamp => _state.Stamp;

    public IReadOnlyList<ApiKeyInfo> Keys => _state.Keys.Select(k => k.Info).ToList();

    public async Task InitializeAsync()
    {
        await using var connection = await database.OpenConfigAsync();
        _state = await LoadAsync(connection);
    }

    public bool VerifyPassword(string password) =>
        _state.PasswordHash is { } hash && PasswordHasher.Verify(password, hash);

    public async Task SetPasswordAsync(string password)
    {
        var hash = PasswordHasher.Hash(password);
        await WriteAsync(async connection =>
        {
            await SetKv(connection, "admin_password", hash);
            await SetKv(connection, "auth_stamp", NewStamp());
        });
        await config.BumpVersionAsync();
    }

    public async Task ClearPasswordAsync()
    {
        await WriteAsync(async connection =>
        {
            await connection.ExecuteAsync("DELETE FROM kv WHERE key = 'admin_password'");
            await SetKv(connection, "auth_stamp", NewStamp());
        });
        await config.BumpVersionAsync();
    }

    /// <summary>What members copy: hashes only, no usage data.</summary>
    public SyncedAuth Export()
    {
        var state = _state;
        return new SyncedAuth(state.PasswordHash, state.Stamp,
            state.Keys.Select(k => new SyncedApiKey(k.Info.Id, k.Info.Name, k.Info.Access, k.SecretHash, k.Info.CreatedAt)).ToArray());
    }

    /// <summary>On a replica: replaces password and keys with the primary's. "Last used" is kept for keys that stay.</summary>
    public Task ApplyAsync(SyncedAuth auth) => WriteAsync(async connection =>
    {
        await using var transaction = await connection.BeginTransactionAsync();
        if (auth.PasswordHash is null)
            await connection.ExecuteAsync("DELETE FROM kv WHERE key = 'admin_password'", transaction: transaction);
        else
            await SetKv(connection, "admin_password", auth.PasswordHash, transaction);
        await SetKv(connection, "auth_stamp", auth.Stamp, transaction);

        var ids = auth.Keys.Select(k => k.Id).ToArray();
        await connection.ExecuteAsync("DELETE FROM api_keys WHERE id NOT IN @ids", new { ids }, transaction);
        foreach (var key in auth.Keys)
        {
            await connection.ExecuteAsync(
                """
                INSERT INTO api_keys (id, name, access, secret_hash, created_at) VALUES (@Id, @Name, @Access, @SecretHash, @CreatedAt)
                ON CONFLICT (id) DO UPDATE SET name = excluded.name, access = excluded.access, secret_hash = excluded.secret_hash,
                    created_at = excluded.created_at
                """,
                new { key.Id, key.Name, Access = (int)key.Access, key.SecretHash, CreatedAt = key.CreatedAt.ToUnixTimeMilliseconds() },
                transaction);
        }

        await transaction.CommitAsync();
    });

    /// <summary>Creates a key and returns the full secret (shown to the user once).</summary>
    public async Task<(string Secret, ApiKeyInfo Info)> CreateKeyAsync(string name, ApiKeyAccess access)
    {
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(5));
        var secret = Base64Url(RandomNumberGenerator.GetBytes(32));
        var now = time.GetUtcNow();
        await WriteAsync(connection => connection.ExecuteAsync(
            "INSERT INTO api_keys (id, name, access, secret_hash, created_at) VALUES (@id, @name, @access, @hash, @now)",
            new { id, name, access = (int)access, hash = HashSecret(secret), now = now.ToUnixTimeMilliseconds() }));
        await config.BumpVersionAsync();
        return ($"{KeyPrefix}{id}.{secret}", Keys.Single(k => k.Id == id));
    }

    public async Task<bool> DeleteKeyAsync(string id)
    {
        if (_state.Keys.All(k => k.Info.Id != id))
            return false;
        await WriteAsync(connection => connection.ExecuteAsync("DELETE FROM api_keys WHERE id = @id", new { id }));
        await config.BumpVersionAsync();
        return true;
    }

    /// <summary>Checks a presented key ("skj_id.secret"). Returns the key, or null when it's unknown or wrong.</summary>
    public ApiKeyInfo? Validate(string presented)
    {
        if (!presented.StartsWith(KeyPrefix, StringComparison.Ordinal))
            return null;
        var dot = presented.IndexOf('.');
        if (dot < 0)
            return null;
        var id = presented[KeyPrefix.Length..dot];
        var key = _state.Keys.FirstOrDefault(k => k.Info.Id == id);
        if (key is null || !CryptographicOperations.FixedTimeEquals(HashSecret(presented[(dot + 1)..]), key.SecretHash))
            return null;

        var now = time.GetUtcNow();
        if (key.Info.LastUsedAt is not { } last || now - last > LastUsedResolution)
            _ = TouchAsync(id, now);
        return key.Info;
    }

    private async Task TouchAsync(string id, DateTimeOffset now)
    {
        try
        {
            await WriteAsync(connection => connection.ExecuteAsync(
                "UPDATE api_keys SET last_used_at = @now WHERE id = @id", new { id, now = now.ToUnixTimeMilliseconds() }));
        }
        catch (Exception)
        {
            // Only bookkeeping; never fail a request over it.
        }
    }

    private static byte[] HashSecret(string secret) => SHA256.HashData(Encoding.UTF8.GetBytes(secret));

    private static string NewStamp() => Base64Url(RandomNumberGenerator.GetBytes(12));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static Task SetKv(Microsoft.Data.Sqlite.SqliteConnection connection, string key, string value,
        System.Data.Common.DbTransaction? transaction = null) =>
        connection.ExecuteAsync("INSERT INTO kv (key, value) VALUES (@key, @value) ON CONFLICT (key) DO UPDATE SET value = excluded.value",
            new { key, value }, transaction);

    private async Task WriteAsync(Func<Microsoft.Data.Sqlite.SqliteConnection, Task> write)
    {
        await _lock.WaitAsync();
        try
        {
            await using var connection = await database.OpenConfigAsync();
            await write(connection);
            _state = await LoadAsync(connection);
        }
        finally
        {
            _lock.Release();
        }
    }

    private static async Task<State> LoadAsync(Microsoft.Data.Sqlite.SqliteConnection connection)
    {
        var kv = (await connection.QueryAsync<(string Key, string Value)>(
                "SELECT key, value FROM kv WHERE key IN ('admin_password', 'auth_stamp')"))
            .ToDictionary(r => r.Key, r => r.Value);
        var keys = (await connection.QueryAsync<KeyRow>(
                "SELECT id, name, access, secret_hash AS SecretHash, created_at AS CreatedAt, last_used_at AS LastUsedAt FROM api_keys ORDER BY created_at"))
            .Select(r => new StoredKey(
                new ApiKeyInfo(r.Id, r.Name, (ApiKeyAccess)r.Access, DateTimeOffset.FromUnixTimeMilliseconds(r.CreatedAt),
                    r.LastUsedAt is { } used ? DateTimeOffset.FromUnixTimeMilliseconds(used) : null),
                r.SecretHash))
            .ToArray();
        return new State(kv.GetValueOrDefault("admin_password"), kv.GetValueOrDefault("auth_stamp") ?? "", keys);
    }

    private sealed record State(string? PasswordHash, string Stamp, IReadOnlyList<StoredKey> Keys);

    private sealed record StoredKey(ApiKeyInfo Info, byte[] SecretHash);

    private sealed class KeyRow
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public long Access { get; set; }
        public byte[] SecretHash { get; set; } = [];
        public long CreatedAt { get; set; }
        public long? LastUsedAt { get; set; }
    }
}
