using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using Skjold.Dns.Filtering;

namespace Skjold.Server.Data;

[Flags]
public enum ConfigChange
{
    None = 0,
    Settings = 1,
    Adlists = 2,
    Rules = 4,
    Local = 8,
    AdlistState = 16,
    LocalRecords = 32,
    /// <summary>Password or API keys (they live in AuthStore but are part of the synced version).</summary>
    Auth = 64,
}

public sealed class ConfigConflictException(string message) : Exception(message);

/// <summary>
/// All configuration, cached in memory and written through to SQLite.
/// Every change to synced config bumps <see cref="Version"/>, which replicas use to notice changes.
/// </summary>
public sealed class ConfigStore(Database database, TimeProvider time)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private volatile State _state = null!;

    public event Action<ConfigChange>? Changed;

    public Guid InstanceId => _state.InstanceId;
    public long Version => _state.Version;
    public SyncedSettings Settings => _state.Settings;
    public LocalSettings Local => _state.Local;
    public IReadOnlyList<Adlist> Adlists => _state.Adlists;
    public IReadOnlyList<Rule> Rules => _state.Rules;
    public IReadOnlyList<LocalDnsRecord> LocalRecords => _state.LocalRecords;
    public IReadOnlyDictionary<long, AdlistState> AdlistStates => _state.AdlistStates;
    /// <summary>ETag of the snapshot this replica last applied.</summary>
    public string? AppliedSnapshotETag => _state.AppliedETag;

    public ConfigSnapshot Snapshot() => new(InstanceId, Local.Name, Version, Settings, Adlists, Rules, LocalRecords, LogCleanups: LogCleanups);

    /// <summary>The latest query log cleanups (synced). Each instance runs the ones after <see cref="LogCleanupDone"/>.</summary>
    public IReadOnlyList<LogCleanup> LogCleanups => _state.LogCleanups;

    /// <summary>The last cleanup this instance ran on its own log (not synced).</summary>
    public long LogCleanupDone => _state.LogCleanupDone;

    private const int KeptCleanups = 20;

    /// <summary>Asks every instance to clean its query log (on the primary; bumps the version).</summary>
    public async Task<LogCleanup> AddLogCleanupAsync(LogCleanupKind kind)
    {
        LogCleanup? added = null;
        await WriteAsync(ConfigChange.Settings, bumpVersion: true, (c, t) =>
        {
            added = new LogCleanup((LogCleanups.Count == 0 ? 0 : LogCleanups[^1].Id) + 1, kind, time.GetUtcNow());
            var kept = LogCleanups.Append(added).TakeLast(KeptCleanups).ToArray();
            return SetKv(c, t, "log_cleanups", JsonSerializer.Serialize(kept, Json));
        });
        return added!;
    }

    public Task SetLogCleanupDoneAsync(long id) =>
        WriteAsync(ConfigChange.None, bumpVersion: false, (c, t) => SetKv(c, t, "log_cleanup_done", id.ToString()));

    /// <summary>The primary that wins between two claims: higher term, then the lower instance id.</summary>
    public static bool Outranks(long term, Guid id, long otherTerm, Guid otherId) =>
        term > otherTerm || (term == otherTerm && id.CompareTo(otherId) < 0);

    public async Task InitializeAsync(LocalSettings initialLocal, SyncedSettings initialSettings, IEnumerable<Adlist> seedAdlists)
    {
        await using var connection = await database.OpenConfigAsync();
        var kv = (await connection.QueryAsync<(string Key, string Value)>("SELECT key, value FROM kv"))
            .ToDictionary(r => r.Key, r => r.Value);

        if (!kv.ContainsKey("instance_id"))
        {
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
            await SetKv(connection, transaction, "instance_id", Guid.NewGuid().ToString());
            await SetKv(connection, transaction, "version", "1");
            await SetKv(connection, transaction, "local", JsonSerializer.Serialize(initialLocal, Json));
            await SetKv(connection, transaction, "settings", JsonSerializer.Serialize(initialSettings, Json));
            if (initialLocal.Role == InstanceRole.Primary)
            {
                foreach (var adlist in seedAdlists)
                    await InsertAdlist(connection, transaction, adlist with { AddedAt = time.GetUtcNow() });
            }

            await transaction.CommitAsync();
        }

        _state = await LoadAsync(connection);
    }

    // ---------- settings ----------

    public Task UpdateSettingsAsync(SyncedSettings settings) =>
        WriteAsync(ConfigChange.Settings, bumpVersion: true, (c, t) => SetKv(c, t, "settings", JsonSerializer.Serialize(settings, Json)));

    public Task UpdateLocalAsync(LocalSettings local) =>
        WriteAsync(ConfigChange.Local, bumpVersion: false, (c, t) => SetKv(c, t, "local", JsonSerializer.Serialize(local, Json)));

    /// <summary>Marks a change to synced data kept elsewhere (password, API keys), so replicas fetch a new snapshot.</summary>
    public Task BumpVersionAsync() => WriteAsync(ConfigChange.Auth, bumpVersion: true, (_, _) => Task.CompletedTask);

    /// <summary>This instance's own member credential (from joining, or made when the first instance joined this primary).</summary>
    public string? MemberCredential => _state.MemberCredential;

    /// <summary>The group's term: raised by every promotion.</summary>
    public long Term => _state.Term;

    /// <summary>Set on a primary that learned another instance took over while it was away.</summary>
    public SupersededInfo? Superseded => _state.Superseded;

    public Task SetMemberCredentialAsync(string credential) =>
        WriteAsync(ConfigChange.Local, bumpVersion: false, (c, t) => SetKv(c, t, "member_credential", credential));

    /// <summary>Promotion: this instance becomes the primary of the group with a new term.</summary>
    public Task BecomePrimaryAsync(long term) =>
        WriteAsync(ConfigChange.Local | ConfigChange.Auth, bumpVersion: true, async (c, t) =>
        {
            await SetKv(c, t, "local", JsonSerializer.Serialize(Local with { Role = InstanceRole.Primary, PrimaryUrl = null, PrimaryId = null }, Json));
            await SetKv(c, t, "group_term", term.ToString());
            await c.ExecuteAsync("DELETE FROM kv WHERE key IN ('applied_etag', 'superseded')", transaction: t);
        });

    /// <summary>Follow (another) primary with this instance's existing credential.</summary>
    public Task FollowAsync(string primaryUrl, Guid primaryId, long term) =>
        WriteAsync(ConfigChange.Local, bumpVersion: false, async (c, t) =>
        {
            await SetKv(c, t, "local", JsonSerializer.Serialize(
                Local with { Role = InstanceRole.Replica, PrimaryUrl = primaryUrl, PrimaryId = primaryId }, Json));
            await SetKv(c, t, "group_term", term.ToString());
            await c.ExecuteAsync("DELETE FROM kv WHERE key = 'superseded'", transaction: t);
        });

    public Task SetSupersededAsync(SupersededInfo? info) =>
        WriteAsync(ConfigChange.Local, bumpVersion: false, (c, t) => info is null
            ? c.ExecuteAsync("DELETE FROM kv WHERE key = 'superseded'", transaction: t)
            : SetKv(c, t, "superseded", JsonSerializer.Serialize(info, Json)));

    /// <summary>After joining: follow the primary with this credential.</summary>
    public Task BecomeReplicaAsync(LocalSettings local, string credential) =>
        WriteAsync(ConfigChange.Local, bumpVersion: false, async (c, t) =>
        {
            await SetKv(c, t, "local", JsonSerializer.Serialize(local, Json));
            await SetKv(c, t, "member_credential", credential);
        });

    /// <summary>Stops following the primary; the copied config stays.</summary>
    public Task BecomeStandaloneAsync() =>
        WriteAsync(ConfigChange.Local, bumpVersion: false, async (c, t) =>
        {
            await SetKv(c, t, "local", JsonSerializer.Serialize(Local with { Role = InstanceRole.Primary, PrimaryUrl = null, PrimaryId = null }, Json));
            await c.ExecuteAsync("DELETE FROM kv WHERE key IN ('member_credential', 'applied_etag', 'superseded', 'group_term')", transaction: t);
        });

    // ---------- adlists ----------

    public async Task<Adlist> AddAdlistAsync(Adlist adlist)
    {
        if (Adlists.Any(a => string.Equals(a.Url, adlist.Url, StringComparison.OrdinalIgnoreCase)))
            throw new ConfigConflictException($"An adlist with URL {adlist.Url} already exists");
        long id = 0;
        await WriteAsync(ConfigChange.Adlists, bumpVersion: true, async (c, t) =>
            id = await InsertAdlist(c, t, adlist with { AddedAt = time.GetUtcNow() }));
        return Adlists.Single(a => a.Id == id);
    }

    public async Task<Adlist?> UpdateAdlistAsync(long id, Func<Adlist, Adlist> update)
    {
        var existing = Adlists.FirstOrDefault(a => a.Id == id);
        if (existing is null)
            return null;
        var updated = update(existing) with { Id = id, AddedAt = existing.AddedAt };
        if (Adlists.Any(a => a.Id != id && string.Equals(a.Url, updated.Url, StringComparison.OrdinalIgnoreCase)))
            throw new ConfigConflictException($"An adlist with URL {updated.Url} already exists");

        await WriteAsync(ConfigChange.Adlists, bumpVersion: true, (c, t) => c.ExecuteAsync(
            "UPDATE adlists SET url = @Url, name = @Name, type = @Type, enabled = @Enabled WHERE id = @Id",
            new { updated.Url, updated.Name, Type = (int)updated.Type, updated.Enabled, Id = id }, t));
        return Adlists.Single(a => a.Id == id);
    }

    public async Task<bool> DeleteAdlistAsync(long id)
    {
        if (Adlists.All(a => a.Id != id))
            return false;
        await WriteAsync(ConfigChange.Adlists, bumpVersion: true, async (c, t) =>
        {
            await c.ExecuteAsync("DELETE FROM adlists WHERE id = @id", new { id }, t);
            await c.ExecuteAsync("DELETE FROM adlist_state WHERE adlist_id = @id", new { id }, t);
        });
        return true;
    }

    public Task SetAdlistStateAsync(AdlistState state) =>
        WriteAsync(ConfigChange.AdlistState, bumpVersion: false, (c, t) => c.ExecuteAsync(
            """
            INSERT INTO adlist_state (adlist_id, url, status, message, last_attempt, last_success, entries, invalid_lines, etag, last_modified)
            VALUES (@AdlistId, @Url, @Status, @Message, @LastAttempt, @LastSuccess, @Entries, @InvalidLines, @ETag, @LastModified)
            ON CONFLICT (adlist_id) DO UPDATE SET
                url = excluded.url, status = excluded.status, message = excluded.message,
                last_attempt = excluded.last_attempt, last_success = excluded.last_success,
                entries = excluded.entries, invalid_lines = excluded.invalid_lines,
                etag = excluded.etag, last_modified = excluded.last_modified
            """,
            new
            {
                state.AdlistId, state.Url, Status = (int)state.Status, state.Message,
                LastAttempt = ToUnix(state.LastAttempt), LastSuccess = ToUnix(state.LastSuccess),
                state.Entries, state.InvalidLines, state.ETag, state.LastModified,
            }, t));

    // ---------- rules ----------

    public async Task<Rule> AddRuleAsync(Rule rule)
    {
        if (Rules.Any(r => r.Type == rule.Type && r.Match == rule.Match && r.Value == rule.Value))
            throw new ConfigConflictException($"The rule {rule.Value} already exists");
        long id = 0;
        await WriteAsync(ConfigChange.Rules, bumpVersion: true, async (c, t) =>
            id = await InsertRule(c, t, rule with { AddedAt = time.GetUtcNow() }));
        return Rules.Single(r => r.Id == id);
    }

    public async Task<Rule?> UpdateRuleAsync(long id, Func<Rule, Rule> update)
    {
        var existing = Rules.FirstOrDefault(r => r.Id == id);
        if (existing is null)
            return null;
        var updated = update(existing) with { Id = id, AddedAt = existing.AddedAt };
        if (Rules.Any(r => r.Id != id && r.Type == updated.Type && r.Match == updated.Match && r.Value == updated.Value))
            throw new ConfigConflictException($"The rule {updated.Value} already exists");

        await WriteAsync(ConfigChange.Rules, bumpVersion: true, (c, t) => c.ExecuteAsync(
            "UPDATE rules SET type = @Type, match = @Match, value = @Value, enabled = @Enabled, comment = @Comment WHERE id = @Id",
            new { Type = (int)updated.Type, Match = (int)updated.Match, updated.Value, updated.Enabled, updated.Comment, Id = id }, t));
        return Rules.Single(r => r.Id == id);
    }

    public async Task<bool> DeleteRuleAsync(long id)
    {
        if (Rules.All(r => r.Id != id))
            return false;
        await WriteAsync(ConfigChange.Rules, bumpVersion: true, (c, t) => c.ExecuteAsync("DELETE FROM rules WHERE id = @id", new { id }, t));
        return true;
    }

    // ---------- local DNS records ----------

    public async Task<LocalDnsRecord> AddLocalRecordAsync(LocalDnsRecord record)
    {
        if (LocalRecords.Any(r => r.Name == record.Name && r.Address == record.Address))
            throw new ConfigConflictException($"{record.Name} already points to {record.Address}");
        long id = 0;
        await WriteAsync(ConfigChange.LocalRecords, bumpVersion: true, async (c, t) =>
            id = await InsertLocalRecord(c, t, record with { AddedAt = time.GetUtcNow() }));
        return LocalRecords.Single(r => r.Id == id);
    }

    public async Task<LocalDnsRecord?> UpdateLocalRecordAsync(long id, Func<LocalDnsRecord, LocalDnsRecord> update)
    {
        var existing = LocalRecords.FirstOrDefault(r => r.Id == id);
        if (existing is null)
            return null;
        var updated = update(existing) with { Id = id, AddedAt = existing.AddedAt };
        if (LocalRecords.Any(r => r.Id != id && r.Name == updated.Name && r.Address == updated.Address))
            throw new ConfigConflictException($"{updated.Name} already points to {updated.Address}");

        await WriteAsync(ConfigChange.LocalRecords, bumpVersion: true, (c, t) => c.ExecuteAsync(
            "UPDATE local_records SET name = @Name, address = @Address, enabled = @Enabled, comment = @Comment WHERE id = @Id",
            new { updated.Name, updated.Address, updated.Enabled, updated.Comment, Id = id }, t));
        return LocalRecords.Single(r => r.Id == id);
    }

    public async Task<bool> DeleteLocalRecordAsync(long id)
    {
        if (LocalRecords.All(r => r.Id != id))
            return false;
        await WriteAsync(ConfigChange.LocalRecords, bumpVersion: true, (c, t) => c.ExecuteAsync("DELETE FROM local_records WHERE id = @id", new { id }, t));
        return true;
    }

    // ---------- sync ----------

    /// <summary>
    /// Replaces all synced config with the primary's snapshot. Ids are kept, so log entries and
    /// adlist state line up across instances. Download state is kept for lists whose URL didn't change.
    /// </summary>
    public Task ApplySnapshotAsync(ConfigSnapshot snapshot) =>
        WriteAsync(ConfigChange.Settings | ConfigChange.Adlists | ConfigChange.Rules | ConfigChange.LocalRecords, bumpVersion: false, async (c, t) =>
        {
            await SetKv(c, t, "settings", JsonSerializer.Serialize(snapshot.Settings, Json));
            await SetKv(c, t, "version", snapshot.Version.ToString());
            await SetKv(c, t, "applied_etag", snapshot.ETag);
            if (snapshot.Group is { } group)
                await SetKv(c, t, "group_term", group.Term.ToString());
            if (snapshot.LogCleanups is { } cleanups)
                await SetKv(c, t, "log_cleanups", JsonSerializer.Serialize(cleanups, Json));
            if (Local.Role == InstanceRole.Replica && Local.PrimaryId != snapshot.InstanceId)
                await SetKv(c, t, "local", JsonSerializer.Serialize(Local with { PrimaryId = snapshot.InstanceId }, Json));

            await c.ExecuteAsync("DELETE FROM adlists", transaction: t);
            foreach (var adlist in snapshot.Adlists)
                await InsertAdlist(c, t, adlist);
            await c.ExecuteAsync(
                "DELETE FROM adlist_state WHERE NOT EXISTS (SELECT 1 FROM adlists a WHERE a.id = adlist_id AND a.url = adlist_state.url)",
                transaction: t);

            await c.ExecuteAsync("DELETE FROM rules", transaction: t);
            foreach (var rule in snapshot.Rules)
                await InsertRule(c, t, rule);

            await c.ExecuteAsync("DELETE FROM local_records", transaction: t);
            foreach (var record in snapshot.LocalRecords ?? [])
                await InsertLocalRecord(c, t, record);
        });

    // ---------- plumbing ----------

    private async Task WriteAsync(ConfigChange change, bool bumpVersion, Func<SqliteConnection, SqliteTransaction, Task> write)
    {
        await _writeLock.WaitAsync();
        try
        {
            await using var connection = await database.OpenConfigAsync();
            await using (var transaction = (SqliteTransaction)await connection.BeginTransactionAsync())
            {
                await write(connection, transaction);
                if (bumpVersion)
                    await connection.ExecuteAsync("UPDATE kv SET value = CAST(value AS INTEGER) + 1 WHERE key = 'version'", transaction: transaction);
                await transaction.CommitAsync();
            }

            _state = await LoadAsync(connection);
        }
        finally
        {
            _writeLock.Release();
        }

        Changed?.Invoke(change);
    }

    private static async Task<State> LoadAsync(SqliteConnection connection)
    {
        var kv = (await connection.QueryAsync<(string Key, string Value)>("SELECT key, value FROM kv"))
            .ToDictionary(r => r.Key, r => r.Value);

        var adlists = (await connection.QueryAsync<AdlistRow>("SELECT id, url, name, type, enabled, added_at AS AddedAt FROM adlists ORDER BY id"))
            .Select(r => new Adlist
            {
                Id = r.Id, Url = r.Url, Name = r.Name, Type = (ListType)r.Type, Enabled = r.Enabled != 0,
                AddedAt = DateTimeOffset.FromUnixTimeMilliseconds(r.AddedAt),
            }).ToArray();

        var states = (await connection.QueryAsync<AdlistStateRow>(
                """
                SELECT adlist_id AS AdlistId, url, status, message, last_attempt AS LastAttempt, last_success AS LastSuccess,
                       entries, invalid_lines AS InvalidLines, etag AS ETag, last_modified AS LastModified
                FROM adlist_state
                """))
            .Select(r => new AdlistState
            {
                AdlistId = r.AdlistId, Url = r.Url, Status = (AdlistUpdateStatus)r.Status, Message = r.Message,
                LastAttempt = FromUnix(r.LastAttempt), LastSuccess = FromUnix(r.LastSuccess),
                Entries = (int)r.Entries, InvalidLines = (int)r.InvalidLines, ETag = r.ETag, LastModified = r.LastModified,
            }).ToDictionary(s => s.AdlistId);

        var rules = (await connection.QueryAsync<RuleRow>("SELECT id, type, match, value, enabled, comment, added_at AS AddedAt FROM rules ORDER BY id"))
            .Select(r => new Rule
            {
                Id = r.Id, Type = (ListType)r.Type, Match = (RuleMatch)r.Match, Value = r.Value, Enabled = r.Enabled != 0,
                Comment = r.Comment, AddedAt = DateTimeOffset.FromUnixTimeMilliseconds(r.AddedAt),
            }).ToArray();

        var localRecords = (await connection.QueryAsync<LocalRecordRow>(
                "SELECT id, name, address, enabled, comment, added_at AS AddedAt FROM local_records ORDER BY name, id"))
            .Select(r => new LocalDnsRecord
            {
                Id = r.Id, Name = r.Name, Address = r.Address, Enabled = r.Enabled != 0, Comment = r.Comment,
                AddedAt = DateTimeOffset.FromUnixTimeMilliseconds(r.AddedAt),
            }).ToArray();

        return new State(
            Guid.Parse(kv["instance_id"]),
            long.Parse(kv["version"]),
            JsonSerializer.Deserialize<SyncedSettings>(kv["settings"], Json)!,
            JsonSerializer.Deserialize<LocalSettings>(kv["local"], Json)!,
            adlists, states, rules, localRecords,
            kv.GetValueOrDefault("applied_etag"), kv.GetValueOrDefault("member_credential"),
            long.TryParse(kv.GetValueOrDefault("group_term"), out var term) ? term : 0,
            kv.GetValueOrDefault("superseded") is { } superseded ? JsonSerializer.Deserialize<SupersededInfo>(superseded, Json) : null,
            kv.GetValueOrDefault("log_cleanups") is { } cleanups ? JsonSerializer.Deserialize<LogCleanup[]>(cleanups, Json)! : [],
            long.TryParse(kv.GetValueOrDefault("log_cleanup_done"), out var done) ? done : 0);
    }

    private static Task SetKv(SqliteConnection connection, SqliteTransaction transaction, string key, string value) =>
        connection.ExecuteAsync(
            "INSERT INTO kv (key, value) VALUES (@key, @value) ON CONFLICT (key) DO UPDATE SET value = excluded.value",
            new { key, value }, transaction);

    private static Task<long> InsertAdlist(SqliteConnection connection, SqliteTransaction transaction, Adlist adlist) =>
        connection.ExecuteScalarAsync<long>(
            """
            INSERT INTO adlists (id, url, name, type, enabled, added_at) VALUES (@Id, @Url, @Name, @Type, @Enabled, @AddedAt)
            RETURNING id
            """,
            new
            {
                Id = adlist.Id == 0 ? (long?)null : adlist.Id, adlist.Url, adlist.Name, Type = (int)adlist.Type, adlist.Enabled,
                AddedAt = adlist.AddedAt.ToUnixTimeMilliseconds(),
            }, transaction);

    private static Task<long> InsertRule(SqliteConnection connection, SqliteTransaction transaction, Rule rule) =>
        connection.ExecuteScalarAsync<long>(
            """
            INSERT INTO rules (id, type, match, value, enabled, comment, added_at) VALUES (@Id, @Type, @Match, @Value, @Enabled, @Comment, @AddedAt)
            RETURNING id
            """,
            new
            {
                Id = rule.Id == 0 ? (long?)null : rule.Id, Type = (int)rule.Type, Match = (int)rule.Match, rule.Value, rule.Enabled,
                rule.Comment, AddedAt = rule.AddedAt.ToUnixTimeMilliseconds(),
            }, transaction);

    private static Task<long> InsertLocalRecord(SqliteConnection connection, SqliteTransaction transaction, LocalDnsRecord record) =>
        connection.ExecuteScalarAsync<long>(
            """
            INSERT INTO local_records (id, name, address, enabled, comment, added_at) VALUES (@Id, @Name, @Address, @Enabled, @Comment, @AddedAt)
            RETURNING id
            """,
            new
            {
                Id = record.Id == 0 ? (long?)null : record.Id, record.Name, record.Address, record.Enabled, record.Comment,
                AddedAt = record.AddedAt.ToUnixTimeMilliseconds(),
            }, transaction);

    private static long? ToUnix(DateTimeOffset? value) => value?.ToUnixTimeMilliseconds();
    private static DateTimeOffset? FromUnix(long? value) => value is { } v ? DateTimeOffset.FromUnixTimeMilliseconds(v) : null;

    private sealed record State(
        Guid InstanceId, long Version, SyncedSettings Settings, LocalSettings Local,
        IReadOnlyList<Adlist> Adlists, IReadOnlyDictionary<long, AdlistState> AdlistStates, IReadOnlyList<Rule> Rules,
        IReadOnlyList<LocalDnsRecord> LocalRecords, string? AppliedETag, string? MemberCredential, long Term, SupersededInfo? Superseded,
        IReadOnlyList<LogCleanup> LogCleanups, long LogCleanupDone);

    private sealed class LocalRecordRow
    {
        public long Id { get; set; }
        public string Name { get; set; } = "";
        public string Address { get; set; } = "";
        public long Enabled { get; set; }
        public string? Comment { get; set; }
        public long AddedAt { get; set; }
    }

    private sealed class AdlistRow
    {
        public long Id { get; set; }
        public string Url { get; set; } = "";
        public string? Name { get; set; }
        public long Type { get; set; }
        public long Enabled { get; set; }
        public long AddedAt { get; set; }
    }

    private sealed class AdlistStateRow
    {
        public long AdlistId { get; set; }
        public string Url { get; set; } = "";
        public long Status { get; set; }
        public string? Message { get; set; }
        public long? LastAttempt { get; set; }
        public long? LastSuccess { get; set; }
        public long Entries { get; set; }
        public long InvalidLines { get; set; }
        public string? ETag { get; set; }
        public string? LastModified { get; set; }
    }

    private sealed class RuleRow
    {
        public long Id { get; set; }
        public long Type { get; set; }
        public long Match { get; set; }
        public string Value { get; set; } = "";
        public long Enabled { get; set; }
        public string? Comment { get; set; }
        public long AddedAt { get; set; }
    }
}
