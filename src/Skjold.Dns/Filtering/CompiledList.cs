using System.Collections.Frozen;

namespace Skjold.Dns.Filtering;

/// <summary>An immutable, fast-lookup set of exact and wildcard domains.</summary>
public sealed class DomainSet
{
    private readonly FrozenSet<string> _exact;
    private readonly FrozenSet<string> _wildcard;
    private readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> _exactLookup;
    private readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> _wildcardLookup;

    public static readonly DomainSet Empty = new([], []);

    public DomainSet(IEnumerable<string> exact, IEnumerable<string> wildcard)
    {
        _exact = exact.ToFrozenSet(StringComparer.Ordinal);
        _wildcard = wildcard.ToFrozenSet(StringComparer.Ordinal);
        _exactLookup = _exact.GetAlternateLookup<ReadOnlySpan<char>>();
        _wildcardLookup = _wildcard.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    public int Count => _exact.Count + _wildcard.Count;
    public bool IsEmpty => Count == 0;

    /// <summary><paramref name="name"/> must already be lowercase without trailing dot.</summary>
    public bool Matches(ReadOnlySpan<char> name)
    {
        if (_exact.Count > 0 && _exactLookup.Contains(name))
            return true;
        if (_wildcard.Count == 0)
            return false;

        var suffix = name;
        while (true)
        {
            if (_wildcardLookup.Contains(suffix))
                return true;
            var dot = suffix.IndexOf('.');
            if (dot < 0)
                return false;
            suffix = suffix[(dot + 1)..];
        }
    }
}

/// <summary>A subscribed list compiled for matching.</summary>
public sealed class CompiledList(long id, ListType type, DomainSet domains, DomainSet exceptions)
{
    public long Id { get; } = id;
    public ListType Type { get; } = type;
    public DomainSet Domains { get; } = domains;
    /// <summary>ABP exceptions (<c>@@||x^</c>) inside the list; always act as allow entries.</summary>
    public DomainSet Exceptions { get; } = exceptions;
    public int Count => Domains.Count + Exceptions.Count;

    public static CompiledList FromParseResult(long id, ListType type, ListParseResult parsed) =>
        new(id, type, new DomainSet(parsed.Exact, parsed.Wildcard), new DomainSet([], parsed.Exceptions));
}
