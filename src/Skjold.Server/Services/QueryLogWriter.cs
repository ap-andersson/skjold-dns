using System.Threading.Channels;
using Dapper;
using Skjold.Dns.Server;
using Skjold.Server.Data;

namespace Skjold.Server.Services;

/// <summary>
/// Receives log entries from the DNS hot path through a bounded channel (never blocks; drops when
/// the disk can't keep up) and writes them to SQLite in batches. Also enforces retention.
/// </summary>
public sealed class QueryLogWriter(Database database, ConfigStore config, TimeProvider time, ILogger<QueryLogWriter> logger, EventLog events)
    : BackgroundService, IQueryLogSink
{
    private const int MaxBatch = 5000;

    private readonly Channel<QueryLogEntry> _channel = Channel.CreateBounded<QueryLogEntry>(
        new BoundedChannelOptions(100_000) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    private long _dropped;
    private TaskCompletionSource _flushed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public long Dropped => Interlocked.Read(ref _dropped);

    public void Write(QueryLogEntry entry)
    {
        if (!_channel.Writer.TryWrite(entry))
            Interlocked.Increment(ref _dropped);
    }

    /// <summary>Waits until everything written so far is in the database (for tests).</summary>
    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        while (_channel.Reader.Count > 0)
            await Task.Delay(10, cancellationToken);
        await Volatile.Read(ref _flushed).Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var lastCleanup = DateTimeOffset.MinValue;
        var batch = new List<QueryLogEntry>(MaxBatch);
        Volatile.Read(ref _flushed).TrySetResult();

        try
        {
            while (await _channel.Reader.WaitToReadAsync(stoppingToken))
            {
                Volatile.Write(ref _flushed, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                // Give the batch a moment to fill: far fewer transactions under load.
                await Task.Delay(200, stoppingToken);
                while (batch.Count < MaxBatch && _channel.Reader.TryRead(out var entry))
                    batch.Add(entry);

                await InsertAsync(batch);
                batch.Clear();
                if (_channel.Reader.Count == 0)
                    Volatile.Read(ref _flushed).TrySetResult();

                if (time.GetUtcNow() - lastCleanup > TimeSpan.FromHours(1))
                {
                    await CleanupAsync();
                    lastCleanup = time.GetUtcNow();
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Write whatever is left on shutdown.
            while (_channel.Reader.TryRead(out var entry))
                batch.Add(entry);
            if (batch.Count > 0)
                await InsertAsync(batch);
        }
    }

    private async Task InsertAsync(List<QueryLogEntry> batch)
    {
        try
        {
            await using var connection = await database.OpenLogAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            // The level at the time of writing decides: lowering it also covers what's still queued.
            var privacy = config.Settings.QueryLogPrivacy;
            var hideDomains = privacy != QueryLogPrivacy.Everything;
            var hideClients = privacy == QueryLogPrivacy.HideDomainsAndClients;
            await connection.ExecuteAsync(
                """
                INSERT INTO queries (ts, client, protocol, name, type, status, rcode, block_source, block_source_id, blocked_cname, upstream, duration_ms)
                VALUES (@Ts, @Client, @Protocol, @Name, @Type, @Status, @RCode, @BlockSource, @BlockSourceId, @BlockedCname, @Upstream, @DurationMs)
                """,
                batch.Select(e => new
                {
                    Ts = e.Timestamp.ToUnixTimeMilliseconds(), Client = hideClients ? "" : e.Client, Protocol = (int)e.Protocol,
                    Name = hideDomains ? "" : e.Name, Type = (int)e.Type, Status = (int)e.Status, RCode = (int)e.RCode,
                    BlockSource = (int)e.BlockSource,
                    // A rule or local record names the domain, so only the kind of source is kept.
                    BlockSourceId = hideDomains && NamesDomain(e.BlockSource) ? 0 : e.BlockSourceId, BlockedCname = hideDomains ? null : e.BlockedCname, e.Upstream,
                    e.DurationMs,
                }),
                transaction);
            await transaction.CommitAsync();
            events.Ended(WriteFailingKey);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to write {Count} query log entries", batch.Count);
            events.Ongoing(WriteFailingKey, EventLevel.Error, "Storage",
                $"The query log can't be written ({ex.Message}). Questions are still answered, but not logged. Is the disk full?");
        }
    }

    private const string WriteFailingKey = "storage:querylog";

    /// <summary>Sources whose name is the domain itself.</summary>
    public static bool NamesDomain(Skjold.Dns.Filtering.FilterSource source) =>
        source is Skjold.Dns.Filtering.FilterSource.Rule or Skjold.Dns.Filtering.FilterSource.LocalRecord;

    private async Task CleanupAsync()
    {
        var cutoff = time.GetUtcNow().AddDays(-Math.Max(1, config.Local.QueryLogRetentionDays)).ToUnixTimeMilliseconds();
        await using var connection = await database.OpenLogAsync();
        var deleted = await connection.ExecuteAsync("DELETE FROM queries WHERE ts < @cutoff", new { cutoff });
        if (deleted > 0)
            logger.LogInformation("Removed {Count} query log entries older than {Days} days", deleted, config.Local.QueryLogRetentionDays);
    }
}
