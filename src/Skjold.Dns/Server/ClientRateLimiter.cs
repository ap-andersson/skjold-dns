using System.Collections.Concurrent;

namespace Skjold.Dns.Server;

/// <summary>What to do with a query after checking the client's rate.</summary>
public enum RateLimitResult
{
    Allowed,
    /// <summary>Over the limit. Refuse it quietly.</summary>
    Refused,
    /// <summary>Over the limit, and the first refusal for this client in <see cref="ClientRateLimiter.ReportInterval"/>: refuse it and say so.</summary>
    RefusedAndReport,
}

/// <summary>
/// Keeps one misbehaving device from crowding out the others, with two rules per client:
/// <list type="number">
/// <item>At most a quarter of the instance's in-flight places (<see cref="DnsSettings.MaxWaitingPerClient"/>) waiting for an
/// upstream at once. This protects the others whatever the upstream timeout is, and costs nothing while upstreams answer fast.</item>
/// <item>At most N queries per second, so one client can't keep the CPU busy or fill the query log. A token bucket:
/// it holds one second's worth and refills at the limit's rate, so short bursts (a page load) pass.</item>
/// </list>
/// </summary>
public sealed class ClientRateLimiter(TimeProvider? time = null)
{
    /// <summary>A client being refused is reported (logged) at most this often.</summary>
    public static readonly TimeSpan ReportInterval = TimeSpan.FromMinutes(1);

    /// <summary>Clients not seen for this long are forgotten (their bucket would be full anyway).</summary>
    private static readonly TimeSpan IdleAfter = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, Bucket> _buckets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _waiting = new(StringComparer.Ordinal);
    private long _lastSweep;

    /// <summary>Clients currently tracked.</summary>
    public int Count => _buckets.Count;

    /// <param name="perSecond">The limit; 0 or less means no limit.</param>
    public RateLimitResult Check(string client, int perSecond)
    {
        if (perSecond <= 0)
            return RateLimitResult.Allowed;

        var now = _time.GetTimestamp();
        SweepIfDue(now);

        var bucket = _buckets.GetOrAdd(client, static (_, state) => new Bucket(state.perSecond, state.now), (perSecond, now));
        lock (bucket)
        {
            var elapsed = _time.GetElapsedTime(bucket.Updated, now).TotalSeconds;
            bucket.Tokens = Math.Min(perSecond, bucket.Tokens + elapsed * perSecond);
            bucket.Updated = now;
            if (bucket.Tokens >= 1)
            {
                bucket.Tokens -= 1;
                return RateLimitResult.Allowed;
            }

            return Refuse(bucket, now);
        }
    }

    /// <summary>
    /// Call before a query waits for an upstream. When it returns <see cref="RateLimitResult.Allowed"/>,
    /// call <see cref="StopWaiting"/> once the upstream answered or gave up.
    /// </summary>
    public RateLimitResult TryStartWaiting(string client, int max)
    {
        while (true)
        {
            if (_waiting.TryGetValue(client, out var count))
            {
                if (count >= max)
                {
                    var now = _time.GetTimestamp();
                    var bucket = _buckets.GetOrAdd(client, static (_, now) => new Bucket(0, now), now);
                    lock (bucket)
                        return Refuse(bucket, now);
                }
                if (_waiting.TryUpdate(client, count + 1, count))
                    return RateLimitResult.Allowed;
            }
            else if (_waiting.TryAdd(client, 1))
            {
                return RateLimitResult.Allowed;
            }
        }
    }

    public void StopWaiting(string client)
    {
        while (true)
        {
            var count = _waiting[client];
            if (count == 1 ? _waiting.TryRemove(new KeyValuePair<string, int>(client, 1)) : _waiting.TryUpdate(client, count - 1, count))
                return;
        }
    }

    /// <summary>Queries the client has waiting for an upstream right now.</summary>
    public int Waiting(string client) => _waiting.GetValueOrDefault(client);

    private RateLimitResult Refuse(Bucket bucket, long now)
    {
        if (bucket.LastReport is { } last && _time.GetElapsedTime(last, now) < ReportInterval)
            return RateLimitResult.Refused;
        bucket.LastReport = now;
        return RateLimitResult.RefusedAndReport;
    }

    private void SweepIfDue(long now)
    {
        var last = Interlocked.Read(ref _lastSweep);
        if (_time.GetElapsedTime(last, now) < IdleAfter || Interlocked.CompareExchange(ref _lastSweep, now, last) != last)
            return;
        foreach (var (client, bucket) in _buckets)
            if (_time.GetElapsedTime(Volatile.Read(ref bucket.Updated), now) >= IdleAfter)
                _buckets.TryRemove(new KeyValuePair<string, Bucket>(client, bucket));
    }

    private sealed class Bucket(double tokens, long updated)
    {
        public double Tokens = tokens;
        public long Updated = updated;
        public long? LastReport;
    }
}
