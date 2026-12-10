using Dapper;
using Skjold.Server.Data;

namespace Skjold.Server.Services;

/// <summary>
/// Runs the query log cleanups asked for anywhere in the group on this instance's own log, once each.
/// Freed space is overwritten (secure_delete) and the WAL truncated, so removed data doesn't linger in the file.
/// </summary>
public sealed class QueryLogCleaner(Database database, ConfigStore config, ILogger<QueryLogCleaner> logger, EventLog events) : IHostedService
{
    private const int Chunk = 50_000;

    // Rules (2) and local records (3) are named by their domain: drop the reference, keep the kind.
    private const string BlankDomains = "name = '', blocked_cname = NULL, block_source_id = CASE WHEN block_source IN (2, 3) THEN 0 ELSE block_source_id END";
    private const string HasDomains = "name <> '' OR blocked_cname IS NOT NULL OR (block_source IN (2, 3) AND block_source_id <> 0)";
    private readonly SemaphoreSlim _lock = new(1, 1);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        config.Changed += OnChanged;
        _ = RunPendingSafeAsync();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        config.Changed -= OnChanged;
        return Task.CompletedTask;
    }

    private void OnChanged(ConfigChange change)
    {
        if (change.HasFlag(ConfigChange.Settings))
            _ = RunPendingSafeAsync();
    }

    private async Task RunPendingSafeAsync()
    {
        try
        {
            await RunPendingAsync();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Query log cleanup failed");
            events.Error("Storage", $"Removing entries from the query log failed ({ex.Message}).");
        }
    }

    /// <summary>Runs the cleanups this instance hasn't run yet. Safe to call any time.</summary>
    public async Task RunPendingAsync(CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            var pending = config.LogCleanups.Where(c => c.Id > config.LogCleanupDone).ToArray();
            if (pending.Length == 0)
                return;

            // Clearing everything makes the earlier ones moot; otherwise the strongest one covers the others.
            var kind = pending.Any(c => c.Kind == LogCleanupKind.ClearAll) ? LogCleanupKind.ClearAll
                : pending.Any(c => c.Kind == LogCleanupKind.RemoveDomainsAndClients) ? LogCleanupKind.RemoveDomainsAndClients
                : LogCleanupKind.RemoveDomains;
            var changed = await CleanAsync(kind, cancellationToken);
            await config.SetLogCleanupDoneAsync(pending[^1].Id);
            logger.LogInformation("Query log cleanup ({Kind}): {Count} entries changed", kind, changed);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<long> CleanAsync(LogCleanupKind kind, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenLogAsync(cancellationToken);
        await connection.ExecuteAsync("PRAGMA secure_delete = ON");
        var sql = kind switch
        {
            LogCleanupKind.ClearAll => "DELETE FROM queries WHERE id IN (SELECT id FROM queries LIMIT @Chunk)",
            LogCleanupKind.RemoveDomains =>
                $"UPDATE queries SET {BlankDomains} WHERE id IN (SELECT id FROM queries WHERE {HasDomains} LIMIT @Chunk)",
            _ => $"UPDATE queries SET {BlankDomains}, client = '' WHERE id IN (SELECT id FROM queries WHERE {HasDomains} OR client <> '' LIMIT @Chunk)",
        };

        // In chunks, so the log writer isn't kept waiting on one long transaction.
        long total = 0;
        int changed;
        do
        {
            changed = await connection.ExecuteAsync(new CommandDefinition(sql, new { Chunk }, cancellationToken: cancellationToken));
            total += changed;
        } while (changed == Chunk);

        await connection.ExecuteAsync("PRAGMA wal_checkpoint(TRUNCATE)");
        return total;
    }
}
