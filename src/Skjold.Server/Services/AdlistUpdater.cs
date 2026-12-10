using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Threading.Channels;
using Skjold.Server.Configuration;
using Skjold.Server.Data;
using Microsoft.Extensions.Options;

namespace Skjold.Server.Services;

/// <summary>
/// Downloads adlists on a schedule and on demand. Uses conditional requests so unchanged lists cost
/// almost nothing, keeps the previous copy when a download fails, and caps list size.
/// </summary>
public sealed class AdlistUpdater : BackgroundService
{
    public const string HttpClientName = "adlists";
    private const long MaxListBytes = 200L * 1024 * 1024;

    private readonly ConfigStore _config;
    private readonly AdlistFiles _files;
    private readonly FilterService _filter;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TimeProvider _time;
    private readonly ILogger<AdlistUpdater> _logger;
    private readonly EventLog _events;
    private readonly bool _autoUpdate;
    /// <summary>Downloads that failed in a row, per list. From <see cref="FailuresBeforeError"/> on, it's an error.</summary>
    private readonly ConcurrentDictionary<long, int> _failures = new();
    public const int FailuresBeforeError = 3;
    private readonly Channel<long?> _requests = Channel.CreateUnbounded<long?>();
    // One update run at a time: the scheduler and the API may both ask for one.
    private readonly SemaphoreSlim _updateLock = new(1, 1);

    public AdlistUpdater(
        ConfigStore config, AdlistFiles files, FilterService filter, IHttpClientFactory httpClientFactory,
        TimeProvider time, IOptions<SkjoldOptions> options, ILogger<AdlistUpdater> logger, EventLog events)
    {
        _events = events;
        _config = config;
        _files = files;
        _filter = filter;
        _httpClientFactory = httpClientFactory;
        _time = time;
        _logger = logger;
        _autoUpdate = options.Value.AutoUpdateAdlists;
        _config.Changed += change =>
        {
            if ((change & ConfigChange.Adlists) != 0)
                OnAdlistsChanged();
        };
    }

    public bool IsUpdating { get; private set; }

    /// <summary>Queue an update of one list, or of all lists when <paramref name="adlistId"/> is null.</summary>
    public void RequestUpdate(long? adlistId = null) => _requests.Writer.TryWrite(adlistId);

    /// <summary>Update right now and wait for it (used by tests and the API's "wait" option).</summary>
    public async Task UpdateAsync(long? adlistId, CancellationToken cancellationToken)
    {
        await _updateLock.WaitAsync(cancellationToken);
        var targets = _config.Adlists.Where(a => adlistId is null || a.Id == adlistId).ToList();
        IsUpdating = true;
        try
        {
            var downloaded = new List<string>();
            foreach (var adlist in targets)
                if (await DownloadAsync(adlist, cancellationToken))
                    downloaded.Add(NameOf(adlist));
            if (downloaded.Count > 0)
            {
                await _filter.RebuildAsync(cancellationToken);
                _events.Info("Lists", downloaded.Count == 1
                    ? $"Downloaded a new version of {downloaded[0]}."
                    : $"Downloaded new versions of {downloaded.Count} lists: {string.Join(", ", downloaded)}.");
            }
        }
        finally
        {
            IsUpdating = false;
            _updateLock.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_autoUpdate)
            RequestMissingOrStale();

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5), _time);
        var timerTask = timer.WaitForNextTickAsync(stoppingToken).AsTask();
        while (!stoppingToken.IsCancellationRequested)
        {
            var readTask = _requests.Reader.WaitToReadAsync(stoppingToken).AsTask();
            var completed = await Task.WhenAny(readTask, timerTask);
            if (completed == timerTask)
            {
                await timerTask;
                if (_autoUpdate)
                    RequestMissingOrStale();
                timerTask = timer.WaitForNextTickAsync(stoppingToken).AsTask();
                continue;
            }

            await readTask;
            var all = false;
            var ids = new HashSet<long>();
            while (_requests.Reader.TryRead(out var request))
            {
                if (request is null)
                    all = true;
                else
                    ids.Add(request.Value);
            }

            try
            {
                if (all)
                    await UpdateAsync(null, stoppingToken);
                else
                    foreach (var id in ids)
                        await UpdateAsync(id, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Adlist update failed");
                _events.Error("Lists", $"Updating the lists failed unexpectedly: {ex.Message}");
            }
        }
    }

    private void OnAdlistsChanged()
    {
        // New lists (or lists whose URL changed) get downloaded right away; removed ones are cleaned up.
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(_files.PathFor(0))!, "*.txt"))
        {
            if (long.TryParse(Path.GetFileNameWithoutExtension(file), out var id) && _config.Adlists.All(a => a.Id != id))
                _files.Delete(id);
        }

        if (_autoUpdate)
            RequestMissingOrStale();
    }

    private void RequestMissingOrStale()
    {
        var interval = TimeSpan.FromHours(Math.Max(1, _config.Settings.AdlistUpdateIntervalHours));
        var now = _time.GetUtcNow();
        foreach (var adlist in _config.Adlists)
        {
            var state = _config.AdlistStates.GetValueOrDefault(adlist.Id);
            var urlChanged = state is not null && state.Url != adlist.Url;
            var missing = !File.Exists(_files.PathFor(adlist.Id));
            var stale = state?.LastAttempt is not { } last || now - last >= interval;
            // Don't hammer a failing list: retry at most every 15 minutes.
            var recentlyFailed = state is { Status: AdlistUpdateStatus.Error, LastAttempt: { } attempt } && now - attempt < TimeSpan.FromMinutes(15);
            if (urlChanged || ((missing || stale) && !recentlyFailed))
                RequestUpdate(adlist.Id);
        }
    }

    /// <summary>Returns true when the cached file changed.</summary>
    private async Task<bool> DownloadAsync(Adlist adlist, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var path = _files.PathFor(adlist.Id);
        var previous = _config.AdlistStates.GetValueOrDefault(adlist.Id);
        var sameUrl = previous is not null && previous.Url == adlist.Url;
        var state = (sameUrl ? previous! : new AdlistState { AdlistId = adlist.Id }) with { Url = adlist.Url, LastAttempt = now };
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, adlist.Url);
            if (sameUrl && File.Exists(path))
            {
                if (previous!.ETag is { } etag && EntityTagHeaderValue.TryParse(etag, out var tag))
                    request.Headers.IfNoneMatch.Add(tag);
                if (previous.LastModified is { } lastModified && DateTimeOffset.TryParse(lastModified, out var since))
                    request.Headers.IfModifiedSince = since;
            }

            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                await _config.SetAdlistStateAsync(state with { Status = AdlistUpdateStatus.NotModified, Message = null, LastSuccess = now });
                Succeeded(adlist);
                return false;
            }

            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaxListBytes)
                throw new InvalidDataException($"List is larger than {MaxListBytes / 1024 / 1024} MB");

            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var target = File.Create(temp))
            {
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    total += read;
                    if (total > MaxListBytes)
                        throw new InvalidDataException($"List is larger than {MaxListBytes / 1024 / 1024} MB");
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
            }

            File.Move(temp, path, overwrite: true);
            _filter.Invalidate(adlist.Id);
            await _config.SetAdlistStateAsync(state with
            {
                Status = AdlistUpdateStatus.Ok,
                Message = null,
                LastSuccess = now,
                ETag = response.Headers.ETag?.ToString(),
                LastModified = response.Content.Headers.LastModified?.ToString("R"),
            });
            _logger.LogInformation("Downloaded adlist {Id} from {Url}", adlist.Id, adlist.Url);
            Succeeded(adlist);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Failed to download adlist {Id} from {Url}: {Message}", adlist.Id, adlist.Url, ex.Message);
            File.Delete(temp);
            await _config.SetAdlistStateAsync(state with { Status = AdlistUpdateStatus.Error, Message = ex.Message });
            Failed(adlist, ex.Message, File.Exists(path));
            return false;
        }
    }

    private static string NameOf(Adlist adlist) => string.IsNullOrWhiteSpace(adlist.Name) ? adlist.Url : adlist.Name;

    private static string FailingKey(long id) => $"list-failing:{id}";

    /// <summary>One failure is a warning; failing <see cref="FailuresBeforeError"/> times in a row is an error until it works.</summary>
    private void Failed(Adlist adlist, string message, bool hasCopy)
    {
        var count = _failures.AddOrUpdate(adlist.Id, 1, (_, n) => n + 1);
        var copy = hasCopy ? "Its last downloaded copy is still used." : "It blocks nothing until a download works.";
        if (count >= FailuresBeforeError)
            _events.Ongoing(FailingKey(adlist.Id), EventLevel.Error, "Lists",
                $"The list {NameOf(adlist)} has failed to download {count} times in a row ({message}). {copy} Check its address under Lists.");
        else
            _events.Warning("Lists", $"Couldn't download the list {NameOf(adlist)} ({message}). {copy}");
    }

    private void Succeeded(Adlist adlist)
    {
        if (_failures.TryRemove(adlist.Id, out _))
            _events.Ended(FailingKey(adlist.Id));
    }
}
