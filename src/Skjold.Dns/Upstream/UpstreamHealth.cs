using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Skjold.Dns.Server;

namespace Skjold.Dns.Upstream;

/// <summary>How one upstream is doing, as this instance sees it.</summary>
/// <param name="State">Up (answered last time), Down (being skipped until <paramref name="DownUntil"/>), or Unknown (not asked yet).</param>
/// <param name="AverageMs">Smoothed response time, when it has answered.</param>
public sealed record UpstreamStatus(
    string Server, UpstreamState State, double? AverageMs, long Answered, long Failed,
    DateTimeOffset? DownUntil, DateTimeOffset? LastFailure, string? LastError);

public enum UpstreamState
{
    Unknown,
    Up,
    Down,
}

/// <summary>
/// Remembers how each upstream answers, to spread queries over them and skip the ones that stopped answering:
/// <list type="bullet">
/// <item>Each answer updates a smoothed response time. The first upstream for a query is picked at random, weighted by
/// speed (twice as fast, twice as likely), so the fastest gets most queries and the others keep being measured.</item>
/// <item>A question that times out while the upstream answers others in the meantime is slow on that name (a recursive
/// resolver chasing a dead domain), not down: it's counted, but nothing else changes.</item>
/// <item>An upstream that doesn't answer is skipped for 30 seconds, then one real query tries it again; each further
/// failure doubles the wait, up to 5 minutes. One answer brings it back.</item>
/// <item>If every upstream is being skipped, they are all tried anyway (soonest back first), so a single upstream,
/// such as a router, keeps working.</item>
/// </list>
/// </summary>
public sealed class UpstreamHealth(TimeProvider? time = null, ILogger<UpstreamHealth>? logger = null, IDnsEvents? events = null)
{
    public static readonly TimeSpan FirstPause = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaxPause = TimeSpan.FromMinutes(5);
    /// <summary>A retry that hasn't reported back after this long (its query was abandoned) may be replaced.</summary>
    private static readonly TimeSpan ProbeGivesUpAfter = TimeSpan.FromSeconds(30);
    /// <summary>Weight of a new response time in the average (the rest is history).</summary>
    private const double Smoothing = 0.3;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ILogger _logger = logger ?? NullLogger<UpstreamHealth>.Instance;
    private readonly IDnsEvents _events = events ?? NoDnsEvents.Instance;
    /// <summary>
    /// Failures in a row before people hear about it: a single lost UDP packet shouldn't make an event, but
    /// failing again when retried (after 30 seconds) should.
    /// </summary>
    public const int ReportAfterFailures = 2;
    private readonly ConcurrentDictionary<UpstreamServer, State> _states = new();

    /// <summary>The order to try <paramref name="servers"/> in for one query.</summary>
    public IReadOnlyList<UpstreamServer> Order(IReadOnlyList<UpstreamServer> servers)
    {
        if (servers.Count <= 1)
            return servers;

        var now = _time.GetUtcNow();
        UpstreamServer? retry = null;
        var up = new List<(UpstreamServer Server, double? Ms)>(servers.Count);
        var down = new List<(UpstreamServer Server, DateTimeOffset Until)>();
        foreach (var server in servers)
        {
            var state = StateOf(server);
            lock (state)
            {
                if (state.DownUntil is not { } until)
                    up.Add((server, state.AverageMs));
                else if (retry is null && now >= until && (state.RetryStarted is not { } started || now - started > ProbeGivesUpAfter))
                {
                    state.RetryStarted = now;
                    retry = server;
                }
                else
                    down.Add((server, until));
            }
        }

        var order = new List<UpstreamServer>(servers.Count);
        if (retry is not null)
            order.Add(retry);
        if (up.Count > 0)
        {
            // Not measured yet: treat as fast as the fastest, so it gets measured.
            var fastest = up.Where(u => u.Ms is not null).Select(u => u.Ms!.Value).DefaultIfEmpty(1).Min();
            var weights = up.Select(u => 1 / Math.Max(0.1, u.Ms ?? fastest)).ToArray();
            var pick = Random.Shared.NextDouble() * weights.Sum();
            var first = 0;
            while (first < weights.Length - 1 && (pick -= weights[first]) > 0)
                first++;
            order.Add(up[first].Server);
            order.AddRange(up.Where((_, i) => i != first).OrderBy(u => u.Ms ?? 0).Select(u => u.Server));
        }
        order.AddRange(down.OrderBy(d => d.Until).Select(d => d.Server));
        return order;
    }

    public void Answered(UpstreamServer server, TimeSpan elapsed)
    {
        var state = StateOf(server);
        bool wasDown, wasReported;
        lock (state)
        {
            var ms = elapsed.TotalMilliseconds;
            state.AverageMs = state.AverageMs is { } average ? average + Smoothing * (ms - average) : ms;
            wasDown = state.DownUntil is not null;
            wasReported = state.Reported;
            state.Reported = false;
            state.DownUntil = null;
            state.RetryStarted = null;
            state.Pause = TimeSpan.Zero;
            state.FailuresInARow = 0;
            state.Answered++;
            state.LastAnswered = _time.GetUtcNow();
        }

        if (wasDown)
            _logger.LogInformation("Upstream {Server} answers again", server);
        if (wasReported)
            _events.UpstreamBack(server);
    }

    /// <summary>True when it answered something in the last <paramref name="within"/> (so a timeout now is a slow name).</summary>
    public bool AnsweredWithin(UpstreamServer server, TimeSpan within)
    {
        var state = StateOf(server);
        lock (state)
            return state.LastAnswered is { } answered && answered > _time.GetUtcNow() - within;
    }

    /// <param name="waited">How long the question waited for it: answers to other questions in that time mean it's up.</param>
    public void Failed(UpstreamServer server, string reason, TimeSpan waited = default)
    {
        var state = StateOf(server);
        var now = _time.GetUtcNow();
        bool wentDown;
        TimeSpan pause;
        int inARow;
        lock (state)
        {
            if (state.LastAnswered is { } answered && answered > now - waited)
            {
                // It answered others while this one waited: slow on this name, not down.
                state.Failed++;
                state.LastFailure = now;
                state.LastError = $"{reason} for one question; it answers others";
                return;
            }

            inARow = ++state.FailuresInARow;
            if (inARow >= ReportAfterFailures)
                state.Reported = true;
            wentDown = state.DownUntil is null;
            state.Pause = pause = state.Pause == TimeSpan.Zero ? FirstPause : TimeSpan.FromTicks(Math.Min(state.Pause.Ticks * 2, MaxPause.Ticks));
            state.DownUntil = now + pause;
            state.RetryStarted = null;
            state.Failed++;
            state.LastFailure = now;
            state.LastError = reason;
        }

        if (wentDown)
            _logger.LogWarning("Upstream {Server} didn't answer ({Reason}); skipping it for {Seconds} s", server, reason, pause.TotalSeconds);
        if (inARow >= ReportAfterFailures)
            _events.UpstreamDown(server, reason, inARow);
    }

    /// <summary>How each of <paramref name="servers"/> is doing.</summary>
    public IReadOnlyList<UpstreamStatus> Status(IEnumerable<UpstreamServer> servers) =>
        servers.Select(server =>
        {
            if (!_states.TryGetValue(server, out var state))
                return new UpstreamStatus(server.ToString(), UpstreamState.Unknown, null, 0, 0, null, null, null);
            lock (state)
            {
                var status = state.DownUntil is not null ? UpstreamState.Down : state.Answered > 0 ? UpstreamState.Up : UpstreamState.Unknown;
                return new UpstreamStatus(server.ToString(), status, state.AverageMs is { } ms ? Math.Round(ms, 1) : null,
                    state.Answered, state.Failed, state.DownUntil, state.LastFailure, state.LastError);
            }
        }).ToList();

    private State StateOf(UpstreamServer server) => _states.GetOrAdd(server, _ => new State());

    private sealed class State
    {
        public double? AverageMs;
        public DateTimeOffset? DownUntil;
        public DateTimeOffset? RetryStarted;
        public TimeSpan Pause;
        public int FailuresInARow;
        /// <summary>Told the events listener it's down, so it hears when it's back.</summary>
        public bool Reported;
        public long Answered;
        public long Failed;
        public DateTimeOffset? LastFailure;
        public DateTimeOffset? LastAnswered;
        public string? LastError;
    }
}
