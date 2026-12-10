using Dapper;
using Microsoft.Data.Sqlite;

namespace Skjold.Server.Data;

/// <summary>
/// Two SQLite files: skjold.db holds configuration, querylog.db holds the (large, write-heavy) query log.
/// Schema changes are numbered scripts applied in order.
/// </summary>
public sealed class Database
{
    private readonly string _configConnectionString;
    private readonly string _logConnectionString;

    public Database(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        _configConnectionString = ConnectionString(Path.Combine(dataDir, "skjold.db"));
        _logConnectionString = ConnectionString(Path.Combine(dataDir, "querylog.db"));
        DataDir = dataDir;
    }

    public string DataDir { get; }

    private static string ConnectionString(string path) => new SqliteConnectionStringBuilder
    {
        DataSource = path,
        Mode = SqliteOpenMode.ReadWriteCreate,
        Cache = SqliteCacheMode.Private,
        DefaultTimeout = 30,
    }.ToString();

    public async Task<SqliteConnection> OpenConfigAsync(CancellationToken cancellationToken = default) =>
        await OpenAsync(_configConnectionString, cancellationToken);

    public async Task<SqliteConnection> OpenLogAsync(CancellationToken cancellationToken = default) =>
        await OpenAsync(_logConnectionString, cancellationToken);

    private static async Task<SqliteConnection> OpenAsync(string connectionString, CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await connection.ExecuteAsync("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON;");
        return connection;
    }

    public async Task MigrateAsync()
    {
        await using (var config = await OpenConfigAsync())
            await ApplyAsync(config, ConfigMigrations);
        await using (var log = await OpenLogAsync())
            await ApplyAsync(log, LogMigrations);
    }

    private static async Task ApplyAsync(SqliteConnection connection, string[] migrations)
    {
        var current = await connection.ExecuteScalarAsync<long>("PRAGMA user_version");
        for (var i = (int)current; i < migrations.Length; i++)
        {
            await using var transaction = await connection.BeginTransactionAsync();
            await connection.ExecuteAsync(migrations[i], transaction: transaction);
            await connection.ExecuteAsync($"PRAGMA user_version = {i + 1}", transaction: transaction);
            await transaction.CommitAsync();
        }
    }

    private static readonly string[] ConfigMigrations =
    [
        """
        CREATE TABLE kv (
            key   TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );
        CREATE TABLE adlists (
            id       INTEGER PRIMARY KEY,
            url      TEXT NOT NULL UNIQUE,
            name     TEXT,
            type     INTEGER NOT NULL,
            enabled  INTEGER NOT NULL,
            added_at INTEGER NOT NULL
        );
        CREATE TABLE adlist_state (
            adlist_id     INTEGER PRIMARY KEY,
            url           TEXT NOT NULL,
            status        INTEGER NOT NULL,
            message       TEXT,
            last_attempt  INTEGER,
            last_success  INTEGER,
            entries       INTEGER NOT NULL DEFAULT 0,
            invalid_lines INTEGER NOT NULL DEFAULT 0,
            etag          TEXT,
            last_modified TEXT
        );
        CREATE TABLE rules (
            id       INTEGER PRIMARY KEY,
            type     INTEGER NOT NULL,
            match    INTEGER NOT NULL,
            value    TEXT NOT NULL,
            enabled  INTEGER NOT NULL,
            comment  TEXT,
            added_at INTEGER NOT NULL,
            UNIQUE (type, match, value)
        );
        """,
        """
        CREATE TABLE local_records (
            id       INTEGER PRIMARY KEY,
            name     TEXT NOT NULL,
            address  TEXT NOT NULL,
            enabled  INTEGER NOT NULL,
            comment  TEXT,
            added_at INTEGER NOT NULL,
            UNIQUE (name, address)
        );
        """,
        """
        CREATE TABLE api_keys (
            id           TEXT PRIMARY KEY,
            name         TEXT NOT NULL,
            access       INTEGER NOT NULL,
            secret_hash  BLOB NOT NULL,
            created_at   INTEGER NOT NULL,
            last_used_at INTEGER
        );
        """,
        """
        CREATE TABLE members (
            id          TEXT PRIMARY KEY,
            name        TEXT NOT NULL,
            url         TEXT,
            secret_hash BLOB NOT NULL,
            joined_at   INTEGER NOT NULL
        );
        """,
        // The member's HTTPS certificate fingerprint, pinned when talking to it.
        "ALTER TABLE members ADD COLUMN fingerprint TEXT;",
    ];

    private static readonly string[] LogMigrations =
    [
        """
        CREATE TABLE queries (
            id              INTEGER PRIMARY KEY,
            ts              INTEGER NOT NULL,
            client          TEXT NOT NULL,
            protocol        INTEGER NOT NULL,
            name            TEXT NOT NULL,
            type            INTEGER NOT NULL,
            status          INTEGER NOT NULL,
            rcode           INTEGER NOT NULL,
            block_source    INTEGER NOT NULL,
            block_source_id INTEGER NOT NULL,
            blocked_cname   TEXT,
            upstream        TEXT,
            duration_ms     REAL NOT NULL
        );
        CREATE INDEX ix_queries_ts ON queries (ts);
        """,
        // The event log (see EventLog). key: set for an ongoing problem, which stays open until ended_at is set.
        """
        CREATE TABLE events (
            id         INTEGER PRIMARY KEY,
            started_at INTEGER NOT NULL,
            ended_at   INTEGER,
            last_at    INTEGER NOT NULL,
            level      INTEGER NOT NULL,
            category   TEXT NOT NULL,
            key        TEXT,
            message    TEXT NOT NULL,
            count      INTEGER NOT NULL
        );
        CREATE INDEX ix_events_started ON events (started_at);
        CREATE INDEX ix_events_open ON events (key) WHERE ended_at IS NULL;
        """,
    ];
}
