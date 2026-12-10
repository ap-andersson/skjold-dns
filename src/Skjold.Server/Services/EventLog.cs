using System.Collections.Concurrent;
using System.Threading.Channels;
using Dapper;
using Microsoft.Data.Sqlite;
using Skjold.Server.Data;

namespace Skjold.Server.Services;

/// <summary>How serious an event is.</summary>
public enum EventLevel
{
    /// <summary>Something normal happened (started, settings changed, lists updated).</summary>
    Info = 0,
    /// <summary>Something odd, but handled (one upstream down while others answer, a list download failed).</summary>
    Warning = 1,
    /// <summary>Something is broken and needs you (every upstream down, the primary unreachable for long).</summary>
    Error = 2,
}

/// <summary>One entry of the event log.</summary>
/// <param name="Ongoing">A problem that is still going on; <paramref name="EndedAt"/> is set once it's over.</param>
/// <param name="Count">How many times it happened while it went on.</param>
public sealed record EventItem(
    long Id, Guid InstanceId, string InstanceName, EventLevel Level, string Category, string Message,
    DateTimeOffset StartedAt, DateTimeOffset? EndedAt, DateTimeOffset LastAt, int Count, bool Ongoing);

/// <summary>
/// The event log: what happened to this instance, in plain sentences, for people rather than for debugging (that's
/// the server log). Kept per instance in the log database for <see cref="Retention"/>.
/// <list type="bullet">
/// <item><see cref="Write"/> records something that happened once.</item>
/// <item><see cref="Ongoing"/> records a problem that goes on: the first call opens one entry, later calls with the
/// same key only count, and <see cref="Ended"/> (or <c>endsAfterQuiet</c> without new calls) closes it. So a
/// problem that repeats for every query is still a single line with a start and an end.</item>
/// </list>
/// Calls never block or throw: entries are written in the background, like the query log.
/// </summary>
public sealed class EventLog(Database database, ConfigStore config, TimeProvider time, ILogger<EventLog> logger) : BackgroundService
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);
    /// <summary>How often an ongoing problem's count and last time are saved, and quiet problems closed.</summary>
    public static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(15);

    private readonly Channel<Func<SqliteConnection, SqliteTransaction, Task>> _writes =
        Channel.CreateBounded<Func<SqliteConnection, SqliteTransaction, Task>>(
            new BoundedChannelOptions(10_000) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    private readonly ConcurrentDictionary<string, Open> _open = new();
    private long _pending;

    public void Write(EventLevel level, string category, string message)
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        Enqueue((c, t) => c.ExecuteAsync(
            "INSERT INTO events (started_at, last_at, level, category, message, count) VALUES (@now, @now, @level, @category, @message, 1)",
            new { now, level = (int)level, category, message }, t));
    }

    public void Info(string category, string message) => Write(EventLevel.Info, category, message);
    public void Warning(string category, string message) => Write(EventLevel.Warning, category, message);
    public void Error(string category, string message) => Write(EventLevel.Error, category, message);

    /// <summary>
    /// A problem that goes on. The first call with <paramref name="key"/> opens an entry; later ones count it and
    /// keep the newest <paramref name="message"/>. It ends with <see cref="Ended"/>, or by itself after
    /// <paramref name="endsAfterQuiet"/> without another call.
    /// </summary>
    public void Ongoing(string key, EventLevel level, string category, string message, TimeSpan? endsAfterQuiet = null)
    {
        var now = time.GetUtcNow();
        var added = false;
        var open = _open.AddOrUpdate(key,
            _ =>
            {
                added = true;
                return new Open(level, message, now, endsAfterQuiet);
            },
            (_, existing) =>
            {
                lock (existing)
                {
                    existing.Count++;
                    existing.Last = now;
                    existing.Message = message;
                    existing.Dirty = true;
                }

                return existing;
            });
        if (!added)
            return;

        var at = now.ToUnixTimeMilliseconds();
        Enqueue((c, t) => c.ExecuteAsync(
            """
            INSERT INTO events (started_at, last_at, level, category, key, message, count)
            VALUES (@at, @at, @level, @category, @key, @message, 1)
            """,
            new { at, level = (int)open.Level, category, key, message }, t));
    }

    /// <summary>Is a problem with this key going on?</summary>
    public bool IsOngoing(string key) => _open.ContainsKey(key);

    /// <summary>Ends the problem with this key, if one is going on. <paramref name="message"/> replaces its text.</summary>
    public void Ended(string key, string? message = null)
    {
        if (!_open.TryRemove(key, out var open))
            return;
        Save(key, open, time.GetUtcNow(), message);
    }

    /// <summary>
    /// The newest entries, newest first. <paramref name="minimum"/> leaves out lower levels; <paramref name="before"/>
    /// (unix ms of a start) continues an earlier page.
    /// </summary>
    public async Task<IReadOnlyList<EventItem>> ListAsync(EventLevel minimum, long? before, int limit, CancellationToken ct)
    {
        await using var connection = await database.OpenLogAsync(ct);
        var rows = await connection.QueryAsync<Row>(new CommandDefinition(
            """
            SELECT id, started_at AS StartedAt, ended_at AS EndedAt, last_at AS LastAt, level, category, key, message, count
            FROM events WHERE level >= @minimum AND (@before IS NULL OR started_at < @before)
            ORDER BY started_at DESC, id DESC LIMIT @limit
            """,
            new { minimum = (int)minimum, before, limit }, cancellationToken: ct));
        return rows.Select(ToItem).ToList();
    }

    /// <summary>Problems going on right now, newest first.</summary>
    public async Task<IReadOnlyList<EventItem>> OngoingAsync(EventLevel minimum, CancellationToken ct)
    {
        await using var connection = await database.OpenLogAsync(ct);
        var rows = await connection.QueryAsync<Row>(new CommandDefinition(
            """
            SELECT id, started_at AS StartedAt, ended_at AS EndedAt, last_at AS LastAt, level, category, key, message, count
            FROM events WHERE key IS NOT NULL AND ended_at IS NULL AND level >= @minimum
            ORDER BY started_at DESC, id DESC
            """,
            new { minimum = (int)minimum }, cancellationToken: ct));
        return rows.Select(ToItem).ToList();
    }

    /// <summary>Waits until everything recorded so far is in the database, saving ongoing counts too (for tests).</summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        Sweep();
        while (Interlocked.Read(ref _pending) > 0)
            await Task.Delay(10, ct);
    }

    /// <summary>
    /// Saves ongoing problems' counts and closes the ones that went quiet. Runs every <see cref="SweepInterval"/>;
    /// public for tests with a fake clock.
    /// </summary>
    public void Sweep()
    {
        var now = time.GetUtcNow();
        foreach (var (key, open) in _open)
        {
            bool quiet;
            lock (open)
                quiet = open.EndsAfterQuiet is { } wait && now - open.Last >= wait;
            if (quiet)
            {
                if (_open.TryRemove(new KeyValuePair<string, Open>(key, open)))
                    Save(key, open, open.Last, null);
            }
            else
            {
                lock (open)
                {
                    if (!open.Dirty)
                        continue;
                    open.Dirty = false;
                }

                Save(key, open, null, null);
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Entries left open by an earlier run can't still be going on: this run starts with nothing known.
        try
        {
            await using var connection = await database.OpenLogAsync(stoppingToken);
            await connection.ExecuteAsync("UPDATE events SET ended_at = last_at WHERE key IS NOT NULL AND ended_at IS NULL");
        }
        catch (SqliteException ex)
        {
            logger.LogWarning("Couldn't close the event log's entries from the last run: {Message}", ex.Message);
        }

        using var timer = new PeriodicTimer(SweepInterval, time);
        var tick = timer.WaitForNextTickAsync(stoppingToken).AsTask();
        var nextPrune = DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            var read = _writes.Reader.WaitToReadAsync(stoppingToken).AsTask();
            try
            {
                if (await Task.WhenAny(read, tick) == tick)
                {
                    await tick;
                    tick = timer.WaitForNextTickAsync(stoppingToken).AsTask();
                    Sweep();
                    if (time.GetUtcNow() >= nextPrune)
                    {
                        nextPrune = time.GetUtcNow().AddHours(6);
                        Enqueue(Prune);
                    }
                    continue;
                }

                await read;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            await WriteBatchAsync(CancellationToken.None);
        }

        // Stopping: what's going on is saved as it stands, and the rest is written.
        Sweep();
        await WriteBatchAsync(CancellationToken.None);
    }

    private async Task WriteBatchAsync(CancellationToken ct)
    {
        var batch = new List<Func<SqliteConnection, SqliteTransaction, Task>>();
        while (batch.Count < 500 && _writes.Reader.TryRead(out var write))
            batch.Add(write);
        if (batch.Count == 0)
            return;

        try
        {
            await using var connection = await database.OpenLogAsync(ct);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
            foreach (var write in batch)
                await write(connection, transaction);
            await transaction.CommitAsync(ct);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException)
        {
            // Nowhere to record it but the server log.
            logger.LogError("Couldn't write {Count} event log entries: {Message}", batch.Count, ex.Message);
        }
        finally
        {
            Interlocked.Add(ref _pending, -batch.Count);
        }
    }

    private Task Prune(SqliteConnection connection, SqliteTransaction transaction) =>
        connection.ExecuteAsync(
            "DELETE FROM events WHERE COALESCE(ended_at, last_at) < @cutoff AND NOT (key IS NOT NULL AND ended_at IS NULL)",
            new { cutoff = (time.GetUtcNow() - Retention).ToUnixTimeMilliseconds() }, transaction);

    /// <summary>Saves an ongoing problem's count, newest text and last time; with <paramref name="endedAt"/>, closes it.</summary>
    private void Save(string key, Open open, DateTimeOffset? endedAt, string? finalMessage)
    {
        long last;
        int count;
        string message;
        lock (open)
        {
            last = open.Last.ToUnixTimeMilliseconds();
            count = open.Count;
            message = finalMessage ?? open.Message;
        }

        var ended = endedAt?.ToUnixTimeMilliseconds();
        Enqueue((c, t) => c.ExecuteAsync(
            """
            UPDATE events SET last_at = @last, count = @count, message = @message, ended_at = @ended
            WHERE key = @key AND ended_at IS NULL
            """,
            new { key, last, count, message, ended }, t));
    }

    private void Enqueue(Func<SqliteConnection, SqliteTransaction, Task> write)
    {
        Interlocked.Increment(ref _pending);
        if (!_writes.Writer.TryWrite(write))
            Interlocked.Decrement(ref _pending);
    }

    private EventItem ToItem(Row r) => new(
        r.Id, config.InstanceId, config.Local.Name, (EventLevel)r.Level, r.Category, r.Message,
        DateTimeOffset.FromUnixTimeMilliseconds(r.StartedAt),
        r.EndedAt is { } ended ? DateTimeOffset.FromUnixTimeMilliseconds(ended) : null,
        DateTimeOffset.FromUnixTimeMilliseconds(r.LastAt), (int)r.Count, r.Key is not null && r.EndedAt is null);

    private sealed class Open(EventLevel level, string message, DateTimeOffset started, TimeSpan? endsAfterQuiet)
    {
        public EventLevel Level { get; } = level;
        public TimeSpan? EndsAfterQuiet { get; } = endsAfterQuiet;
        public DateTimeOffset Started { get; } = started;
        public string Message = message;
        public DateTimeOffset Last = started;
        public int Count = 1;
        public bool Dirty;
    }

    private sealed class Row
    {
        public long Id { get; set; }
        public long StartedAt { get; set; }
        public long? EndedAt { get; set; }
        public long LastAt { get; set; }
        public long Level { get; set; }
        public string Category { get; set; } = "";
        public string? Key { get; set; }
        public string Message { get; set; } = "";
        public long Count { get; set; }
    }
}

/// <summary>Names what changed between two versions of a settings object, in words ("rate limit per second").</summary>
public static class SettingsChanges
{
    public static IReadOnlyList<string> Describe<T>(T before, T after)
    {
        var a = System.Text.Json.JsonSerializer.SerializeToElement(before);
        var b = System.Text.Json.JsonSerializer.SerializeToElement(after);
        var changed = new List<string>();
        foreach (var property in b.EnumerateObject())
        {
            if (a.TryGetProperty(property.Name, out var old) && old.GetRawText() == property.Value.GetRawText())
                continue;
            changed.Add(Words(property.Name));
        }

        return changed;
    }

    /// <summary>"RateLimitPerSecond" → "rate limit per second".</summary>
    private static string Words(string name) =>
        System.Text.RegularExpressions.Regex.Replace(name, "(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])", " ").ToLowerInvariant();
}
