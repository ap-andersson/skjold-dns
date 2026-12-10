using System.Collections.Concurrent;
using Skjold.Dns.Server;
using Skjold.Dns.Upstream;

namespace Skjold.Server.Services;

/// <summary>
/// Turns what the DNS side notices into event log entries:
/// <list type="bullet">
/// <item>An upstream that keeps failing is a warning while others still answer, for as long as it's down.</item>
/// <item>When every upstream is down, that's one error until any of them answers again.</item>
/// <item>A device being rate limited is a warning, which ends after five quiet minutes.</item>
/// <item>A full listener (queries dropped) is a warning, which ends after two quiet minutes.</item>
/// </list>
/// </summary>
public sealed class DnsEventReporter(EventLog events, IDnsSettingsProvider settings) : IDnsEvents
{
    public const string Category = "DNS";
    private const string AllDownKey = "upstreams:all-down";
    private readonly ConcurrentDictionary<UpstreamServer, string> _down = new();

    public void UpstreamDown(UpstreamServer server, string reason, int failuresInARow)
    {
        _down[server] = reason;
        var upstreams = settings.Current.Upstreams;
        // Upstreams taken out of the settings aren't down any more as far as anyone cares.
        foreach (var gone in _down.Keys.Where(s => !upstreams.Contains(s)).ToList())
        {
            _down.TryRemove(gone, out _);
            events.Ended(Key(gone));
        }

        if (upstreams.Count > 0 && upstreams.All(_down.ContainsKey))
        {
            // One error says it all; "the others answer instead" isn't true any more.
            foreach (var each in upstreams)
                events.Ended(Key(each));
            events.Ongoing(AllDownKey, EventLevel.Error, Category,
                upstreams.Count == 1
                    ? $"The upstream {server} doesn't answer ({reason}). Questions Skjold can't answer itself fail until it's back."
                    : $"None of the upstreams answers (last: {server}, {reason}). Questions Skjold can't answer itself fail until one is back.");
            return;
        }

        events.Ongoing(Key(server), EventLevel.Warning, Category,
            $"The upstream {server} doesn't answer ({reason}). The other upstreams answer instead.");
    }

    public void UpstreamBack(UpstreamServer server)
    {
        _down.TryRemove(server, out _);
        events.Ended(Key(server));
        events.Ended(AllDownKey);
    }

    public void ClientRateLimited(string client, string reason) =>
        events.Ongoing($"ratelimit:{client}", EventLevel.Warning, Category,
            $"The device {client} {reason}, so Skjold refuses part of its questions (Settings → Rate limit).",
            TimeSpan.FromMinutes(5));

    public void ListenerFull() =>
        events.Ongoing("listener:full", EventLevel.Warning, Category,
            "Too many questions were waiting at once, so some were dropped. Usually an upstream that answers slowly; " +
            "a larger setting under Instances → Questions handled at once gives more room.",
            TimeSpan.FromMinutes(2));

    private static string Key(UpstreamServer server) => $"upstream:{server}";
}
