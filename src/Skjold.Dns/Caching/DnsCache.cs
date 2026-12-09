using System.Buffers.Binary;
using System.Collections.Concurrent;
using Skjold.Dns.Protocol;

namespace Skjold.Dns.Caching;

/// <summary>
/// Identifies a cacheable question. Queries with and without EDNS, the DO bit or the CD bit get
/// different upstream answers (OPT records, DNSSEC records, validation), so they are cached apart.
/// </summary>
public readonly record struct CacheKey(string Name, ushort Type, ushort Class, byte Variant)
{
    public static CacheKey For(DnsQuery query)
    {
        byte variant = 0;
        if (query.Edns is { } edns)
        {
            variant |= 1;
            if (edns.DnssecOk)
                variant |= 2;
        }

        if (query.CheckingDisabled)
            variant |= 4;
        return new CacheKey(query.Question.Name, query.Question.Type, query.Question.Class, variant);
    }
}

public sealed record CacheOptions(int MaxEntries = 10_000, uint MinTtl = 0, uint MaxTtl = 86_400, uint MaxNegativeTtl = 3_600);

/// <summary>An answer served from the cache: a fresh copy with the client's ID and counted-down TTLs.</summary>
/// <param name="ShouldPrefetch">
/// The entry is in the last 10% of its lifetime and nobody has started refreshing it yet. Only one caller per
/// entry gets true; that caller should refresh the entry in the background.
/// </param>
public sealed record CachedAnswer(byte[] Message, IReadOnlyList<string> CanonicalNames, string Upstream, uint RemainingTtl, bool ShouldPrefetch = false);

public sealed record CacheStats(int Entries, long Hits, long Misses, long Inserts, long Evictions, long Prefetches = 0)
{
    public double HitRate => Hits + Misses == 0 ? 0 : (double)Hits / (Hits + Misses);
}

/// <summary>
/// Caches upstream responses as raw bytes and serves copies with the TTLs counted down.
/// Positive answers live as long as their smallest answer TTL; NXDOMAIN/NODATA as long as the SOA
/// says (RFC 2308). Both are clamped to the configured minimum and maximum. When full, expired
/// entries go first, then the least recently used.
/// </summary>
public sealed class DnsCache(TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<CacheKey, Entry> _entries = new();
    private readonly Lock _evictionLock = new();
    private int _count;
    private long _hits;
    private long _misses;
    private long _inserts;
    private long _evictions;
    private long _prefetches;

    /// <summary>Entries enter the prefetch window when this share of their lifetime (or less) remains.</summary>
    public const double PrefetchWindow = 0.1;

    public CacheStats Stats => new(Volatile.Read(ref _count), Interlocked.Read(ref _hits), Interlocked.Read(ref _misses),
        Interlocked.Read(ref _inserts), Interlocked.Read(ref _evictions), Interlocked.Read(ref _prefetches));

    /// <summary>Counts a background refresh that stored a new answer.</summary>
    public void CountPrefetch() => Interlocked.Increment(ref _prefetches);

    public bool TryGet(CacheKey key, ushort id, out CachedAnswer? answer)
    {
        answer = null;
        if (!_entries.TryGetValue(key, out var entry))
        {
            Interlocked.Increment(ref _misses);
            return false;
        }

        var elapsed = (uint)Math.Min(uint.MaxValue, _time.GetElapsedTime(entry.StoredAt).TotalSeconds);
        if (elapsed >= entry.Lifetime)
        {
            Remove(key, entry);
            Interlocked.Increment(ref _misses);
            return false;
        }

        entry.LastUsed = _time.GetTimestamp();
        var message = (byte[])entry.Message.Clone();
        DnsHeader.WriteId(message, id);
        foreach (var (offset, ttl) in entry.Ttls)
            BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(offset), ttl > elapsed ? ttl - elapsed : 0);

        var remaining = entry.Lifetime - elapsed;
        var prefetch = remaining <= entry.Lifetime * PrefetchWindow && entry.TryClaimPrefetch();

        Interlocked.Increment(ref _hits);
        answer = new CachedAnswer(message, entry.CanonicalNames, entry.Upstream, remaining, prefetch);
        return true;
    }

    /// <summary>Stores a response if it is cacheable. Returns true when it was stored.</summary>
    public bool Store(CacheKey key, ReadOnlySpan<byte> response, DnsResponseInfo info, string upstream, CacheOptions options)
    {
        if (options.MaxEntries <= 0 || info.Header.IsTruncated)
            return false;

        uint? lifetime = info.RCode switch
        {
            DnsRCode.NoError when info.AnswerCount > 0 => info.MinTtl,
            DnsRCode.NoError or DnsRCode.NXDomain => info.NegativeTtl is { } negative
                ? Math.Min(negative, options.MaxNegativeTtl)
                : null,
            _ => null,
        };
        if (lifetime is null)
            return false;

        var effectiveLifetime = Clamp(lifetime.Value, options);
        if (effectiveLifetime == 0)
            return false;

        var message = response.ToArray();
        var ttls = new (int Offset, uint Ttl)[info.TtlOffsets.Count];
        for (var i = 0; i < ttls.Length; i++)
        {
            var offset = info.TtlOffsets[i];
            var original = BinaryPrimitives.ReadUInt32BigEndian(message.AsSpan(offset));
            ttls[i] = (offset, Clamp(original > int.MaxValue ? 0 : original, options));
        }

        var now = _time.GetTimestamp();
        var entry = new Entry(message, ttls, now, effectiveLifetime, info.CanonicalNames, upstream) { LastUsed = now };

        if (Volatile.Read(ref _count) >= options.MaxEntries)
            MakeRoom(options.MaxEntries);

        _entries.AddOrUpdate(key,
            _ =>
            {
                Interlocked.Increment(ref _count);
                return entry;
            },
            (_, _) => entry);
        Interlocked.Increment(ref _inserts);
        return true;
    }

    public void Clear()
    {
        foreach (var key in _entries.Keys)
            if (_entries.TryRemove(key, out _))
                Interlocked.Decrement(ref _count);
    }

    private static uint Clamp(uint ttl, CacheOptions options) => Math.Min(Math.Max(ttl, options.MinTtl), options.MaxTtl);

    private void Remove(CacheKey key, Entry entry)
    {
        if (_entries.TryRemove(new KeyValuePair<CacheKey, Entry>(key, entry)))
            Interlocked.Decrement(ref _count);
    }

    private void MakeRoom(int maxEntries)
    {
        // One thread evicts at a time; others just insert (the cache may briefly exceed its size).
        if (!_evictionLock.TryEnter())
            return;
        try
        {
            foreach (var (key, entry) in _entries)
                if (_time.GetElapsedTime(entry.StoredAt).TotalSeconds >= entry.Lifetime)
                    Remove(key, entry);

            var excess = Volatile.Read(ref _count) - maxEntries + Math.Max(1, maxEntries / 10);
            if (excess <= 0)
                return;

            foreach (var (key, entry) in _entries.OrderBy(e => e.Value.LastUsed).Take(excess).ToList())
            {
                Remove(key, entry);
                Interlocked.Increment(ref _evictions);
            }
        }
        finally
        {
            _evictionLock.Exit();
        }
    }

    private sealed class Entry(byte[] message, (int Offset, uint Ttl)[] ttls, long storedAt, uint lifetime, IReadOnlyList<string> canonicalNames, string upstream)
    {
        public byte[] Message { get; } = message;
        public (int Offset, uint Ttl)[] Ttls { get; } = ttls;
        public long StoredAt { get; } = storedAt;
        public uint Lifetime { get; } = lifetime;
        public IReadOnlyList<string> CanonicalNames { get; } = canonicalNames;
        public string Upstream { get; } = upstream;
        public long LastUsed { get; set; }

        private int _prefetchClaimed;

        /// <summary>True for the first caller only. A refresh stores a new entry, which starts unclaimed.</summary>
        public bool TryClaimPrefetch() => Interlocked.Exchange(ref _prefetchClaimed, 1) == 0;
    }
}
