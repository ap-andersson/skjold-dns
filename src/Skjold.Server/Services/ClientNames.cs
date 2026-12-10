using System.Collections.Concurrent;
using System.Net;
using Skjold.Dns.Local;
using Skjold.Dns.Protocol;
using Skjold.Dns.Server;
using Skjold.Dns.Upstream;

namespace Skjold.Server.Services;

/// <summary>
/// Names for the devices in the query log and stats, shown next to their addresses. They come from the local DNS
/// records, then from a reverse lookup at the upstreams on your own network (a router knows its DHCP names).
/// Public upstreams are never asked, so with only those the local records are the only source. Lookups are
/// Skjold's own: they don't go through the query log or the rate limit, and answers are kept for a while.
/// </summary>
public sealed class ClientNames(
    LocalRecordEngine localRecords, IDnsSettingsProvider settings, IUpstreamForwarder forwarder, TimeProvider time,
    ILogger<ClientNames> logger)
{
    private static readonly TimeSpan KeepFound = TimeSpan.FromHours(1);
    private static readonly TimeSpan KeepNotFound = TimeSpan.FromMinutes(10);
    /// <summary>How long a request waits for lookups it started; slower ones finish in the background for next time.</summary>
    private static readonly TimeSpan Wait = TimeSpan.FromMilliseconds(500);
    private const int MaxRemembered = 10_000;

    private readonly ConcurrentDictionary<string, Lookup> _lookups = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _concurrent = new(8);

    /// <summary>Names for each client address (clients without names are left out).</summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> NamesAsync(IEnumerable<string> clients, CancellationToken cancellationToken)
    {
        var addresses = clients.Distinct(StringComparer.Ordinal)
            .Select(c => IPAddress.TryParse(c, out var a) ? (Client: c, Address: a) : default)
            .Where(c => c.Address is not null)
            .ToList();

        var upstreams = settings.Current.Upstreams.Where(u => PrivateNames.IsPrivateAddress(u.EndPoint.Address)).ToArray();
        var lookups = upstreams.Length == 0 ? [] : addresses.Select(c => (c.Client, Task: LookupAsync(c.Address!, upstreams))).ToList();
        if (lookups.Count > 0)
            await Task.WhenAny(Task.WhenAll(lookups.Select(l => l.Task)), Task.Delay(Wait, time, cancellationToken));

        var fromRouter = lookups.ToDictionary(l => l.Client, l => l.Task.IsCompletedSuccessfully ? l.Task.Result : []);
        var local = localRecords.Current;
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var (client, address) in addresses)
        {
            var names = local.NamesFor(address!)
                .Concat(fromRouter.GetValueOrDefault(client) ?? [])
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (names.Length > 0)
                result[client] = names;
        }

        return result;
    }

    /// <summary>The clients among <paramref name="clients"/> with a name containing <paramref name="text"/>.</summary>
    public async Task<IReadOnlyList<string>> MatchingAsync(IEnumerable<string> clients, string text, CancellationToken cancellationToken)
    {
        var names = await NamesAsync(clients, cancellationToken);
        return names.Where(kv => kv.Value.Any(n => n.Contains(text, StringComparison.OrdinalIgnoreCase))).Select(kv => kv.Key).ToList();
    }

    private Task<string[]> LookupAsync(IPAddress address, UpstreamServer[] upstreams)
    {
        var key = address.ToString();
        var now = time.GetUtcNow();
        if (_lookups.TryGetValue(key, out var known) && (!known.Task.IsCompleted || known.Expires > now))
            return known.Task;

        if (_lookups.Count >= MaxRemembered)
            _lookups.Clear();
        var lookup = new Lookup(AskAsync(address, upstreams));
        _lookups[key] = lookup;
        _ = lookup.Task.ContinueWith(t => lookup.Expires = time.GetUtcNow() + (t.Result.Length > 0 ? KeepFound : KeepNotFound),
            TaskScheduler.Default);
        return lookup.Task;
    }

    private async Task<string[]> AskAsync(IPAddress address, UpstreamServer[] upstreams)
    {
        await _concurrent.WaitAsync();
        try
        {
            var request = DnsQueryBuilder.Build(LocalRecordSet.ReverseName(address), DnsType.PTR);
            var response = await forwarder.ForwardAsync(
                request, DnsQuery.Parse(request), upstreams, clientUsesTcp: false, settings.Current.UpstreamTimeout, CancellationToken.None);
            return response is null ? [] : DnsResponseInfo.Parse(response.Message).PointerNames.ToArray();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Reverse lookup of {Address} failed", address);
            return [];
        }
        finally
        {
            _concurrent.Release();
        }
    }

    private sealed class Lookup(Task<string[]> task)
    {
        public Task<string[]> Task { get; } = task;
        public DateTimeOffset Expires { get; set; } = DateTimeOffset.MaxValue;
    }
}
