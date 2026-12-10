using System.Collections.Concurrent;
using System.Diagnostics;
using Skjold.Dns.Filtering;
using Skjold.Server.Data;

namespace Skjold.Server.Services;

/// <summary>
/// Builds the <see cref="FilterSnapshot"/> from enabled adlists (their cached files) and enabled rules,
/// and swaps it into the <see cref="FilterEngine"/>. Parsed lists are cached per file version, so a rule
/// change doesn't reparse a million domains.
/// </summary>
public sealed class FilterService : BackgroundService
{
    private readonly ConfigStore _config;
    private readonly FilterEngine _engine;
    private readonly AdlistFiles _files;
    private readonly ILogger<FilterService> _logger;
    private readonly ConcurrentDictionary<long, CachedList> _cache = new();
    private readonly SemaphoreSlim _rebuildSignal = new(0);
    private readonly SemaphoreSlim _buildLock = new(1, 1);
    // Counts change requests, and which count the current snapshot includes. An API edit rebuilds right away
    // (so the change works when the call returns); the background loop then sees nothing is left to do.
    private long _requested;
    private long _built;

    public FilterService(ConfigStore config, FilterEngine engine, AdlistFiles files, ILogger<FilterService> logger)
    {
        _config = config;
        _engine = engine;
        _files = files;
        _logger = logger;
        _config.Changed += change =>
        {
            if ((change & (ConfigChange.Adlists | ConfigChange.Rules)) != 0)
                RequestRebuild();
        };
    }

    public DateTimeOffset? LastBuild { get; private set; }
    public TimeSpan LastBuildDuration { get; private set; }

    public void RequestRebuild()
    {
        Interlocked.Increment(ref _requested);
        _rebuildSignal.Release();
    }

    /// <summary>Forget the parsed copy of a list whose file changed.</summary>
    public void Invalidate(long adlistId) => _cache.TryRemove(adlistId, out _);

    /// <summary>The first build happens in Program before DNS starts, so we never answer unfiltered.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await _rebuildSignal.WaitAsync(stoppingToken);
            // Coalesce bursts of changes (e.g. a sync applying many things, or several lists finishing).
            await Task.Delay(TimeSpan.FromMilliseconds(300), stoppingToken);
            while (_rebuildSignal.CurrentCount > 0)
                await _rebuildSignal.WaitAsync(stoppingToken);
            if (Interlocked.Read(ref _built) < Interlocked.Read(ref _requested))
                await RebuildAsync(stoppingToken);
        }
    }

    public async Task RebuildAsync(CancellationToken cancellationToken = default)
    {
        await _buildLock.WaitAsync(cancellationToken);
        try
        {
            var upTo = Interlocked.Read(ref _requested);
            var stopwatch = Stopwatch.StartNew();
            var lists = new List<CompiledList>();
            foreach (var adlist in _config.Adlists.Where(a => a.Enabled))
            {
                var compiled = await GetCompiledAsync(adlist, cancellationToken);
                if (compiled is not null)
                    lists.Add(compiled);
            }

            var rules = _config.Rules.Where(r => r.Enabled).Select(r => new DomainRule(r.Id, r.Type, r.Match, r.Value));
            var snapshot = await Task.Run(() => new FilterSnapshot(lists, rules), cancellationToken);
            _engine.Swap(snapshot);

            // Drop cache entries for lists that no longer exist.
            foreach (var id in _cache.Keys.Where(id => _config.Adlists.All(a => a.Id != id)))
                _cache.TryRemove(id, out _);

            Interlocked.Exchange(ref _built, upTo);
            LastBuild = DateTimeOffset.UtcNow;
            LastBuildDuration = stopwatch.Elapsed;
            _logger.LogInformation("Filter rebuilt in {Elapsed} ms: {Lists} lists, {Domains} blocked domains, {Rules} rules",
                stopwatch.ElapsedMilliseconds, lists.Count, snapshot.BlockedDomainCount, _config.Rules.Count(r => r.Enabled));
        }
        finally
        {
            _buildLock.Release();
        }
    }

    private async Task<CompiledList?> GetCompiledAsync(Adlist adlist, CancellationToken cancellationToken)
    {
        var file = new FileInfo(_files.PathFor(adlist.Id));
        if (!file.Exists)
            return null;

        var key = (adlist.Url, adlist.Type, file.LastWriteTimeUtc, file.Length);
        if (_cache.TryGetValue(adlist.Id, out var cached) && cached.Key == key)
            return cached.List;

        var compiled = await Task.Run(() =>
        {
            using var reader = file.OpenText();
            var parsed = ListParser.Parse(reader);
            return (List: CompiledList.FromParseResult(adlist.Id, adlist.Type, parsed), parsed.TotalEntries, parsed.InvalidLines);
        }, cancellationToken);

        _cache[adlist.Id] = new CachedList(key, compiled.List);

        var state = _config.AdlistStates.GetValueOrDefault(adlist.Id) ?? new AdlistState { AdlistId = adlist.Id, Url = adlist.Url };
        if (state.Entries != compiled.TotalEntries || state.InvalidLines != compiled.InvalidLines)
            await _config.SetAdlistStateAsync(state with { Url = adlist.Url, Entries = compiled.TotalEntries, InvalidLines = compiled.InvalidLines });

        return compiled.List;
    }

    private sealed record CachedList((string Url, ListType Type, DateTime Modified, long Length) Key, CompiledList List);
}
