using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace Skjold.Dns.Filtering;

/// <summary>
/// An immutable filter: subscribed lists plus custom rules. Rebuilt and swapped atomically
/// whenever configuration changes, so lookups never take a lock.
/// Precedence: any allow match wins over any block match.
/// </summary>
public sealed class FilterSnapshot
{
    public static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(50);
    public static readonly FilterSnapshot Empty = new([], []);

    private readonly CompiledList[] _allowLists;
    private readonly CompiledList[] _blockLists;
    private readonly RuleSet _allowRules;
    private readonly RuleSet _blockRules;

    public FilterSnapshot(IEnumerable<CompiledList> lists, IEnumerable<DomainRule> rules)
    {
        var listArray = lists.ToArray();
        _allowLists = listArray.Where(l => l.Type == ListType.Allow).ToArray();
        _blockLists = listArray.Where(l => l.Type == ListType.Block).ToArray();
        var ruleArray = rules.ToArray();
        _allowRules = new RuleSet(ruleArray.Where(r => r.Type == ListType.Allow));
        _blockRules = new RuleSet(ruleArray.Where(r => r.Type == ListType.Block));
        BlockedDomainCount = _blockLists.Sum(l => l.Domains.Count);
    }

    /// <summary>Total entries in enabled block lists (duplicates across lists counted once per list).</summary>
    public int BlockedDomainCount { get; }

    public FilterDecision Evaluate(string name)
    {
        if (_allowRules.Match(name) is { } allowRule)
            return new FilterDecision(FilterAction.Allowed, FilterSource.Rule, allowRule, name);
        foreach (var list in _allowLists)
            if (list.Domains.Matches(name) || list.Exceptions.Matches(name))
                return new FilterDecision(FilterAction.Allowed, FilterSource.List, list.Id, name);
        foreach (var list in _blockLists)
            if (list.Exceptions.Matches(name))
                return new FilterDecision(FilterAction.Allowed, FilterSource.List, list.Id, name);

        if (_blockRules.Match(name) is { } blockRule)
            return new FilterDecision(FilterAction.Blocked, FilterSource.Rule, blockRule, name);
        foreach (var list in _blockLists)
            if (list.Domains.Matches(name))
                return new FilterDecision(FilterAction.Blocked, FilterSource.List, list.Id, name);

        return FilterDecision.NoMatch;
    }

    /// <summary>Every list and rule matching the name, for the "why is this blocked?" tool.</summary>
    public IReadOnlyList<FilterDecision> EvaluateAll(string name)
    {
        var result = new List<FilterDecision>();
        foreach (var id in _allowRules.MatchAll(name))
            result.Add(new FilterDecision(FilterAction.Allowed, FilterSource.Rule, id, name));
        foreach (var list in _allowLists.Concat(_blockLists))
            if ((list.Type == ListType.Allow && list.Domains.Matches(name)) || list.Exceptions.Matches(name))
                result.Add(new FilterDecision(FilterAction.Allowed, FilterSource.List, list.Id, name));
        foreach (var id in _blockRules.MatchAll(name))
            result.Add(new FilterDecision(FilterAction.Blocked, FilterSource.Rule, id, name));
        foreach (var list in _blockLists)
            if (list.Domains.Matches(name))
                result.Add(new FilterDecision(FilterAction.Blocked, FilterSource.List, list.Id, name));
        return result;
    }

    /// <summary>Validates a regex rule the same way it will be compiled. Returns an error message or null.</summary>
    public static string? ValidateRegex(string pattern)
    {
        try
        {
            _ = CreateRegex(pattern);
            return null;
        }
        catch (ArgumentException ex)
        {
            return ex.Message;
        }
        catch (NotSupportedException ex)
        {
            return ex.Message;
        }
    }

    internal static Regex CreateRegex(string pattern) =>
        new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, RegexTimeout);

    private sealed class RuleSet
    {
        private readonly FrozenDictionary<string, long> _exact;
        private readonly FrozenDictionary<string, long> _wildcard;
        private readonly FrozenDictionary<string, long>.AlternateLookup<ReadOnlySpan<char>> _wildcardLookup;
        private readonly (long Id, Regex Regex)[] _regexes;

        public RuleSet(IEnumerable<DomainRule> rules)
        {
            var exact = new Dictionary<string, long>(StringComparer.Ordinal);
            var wildcard = new Dictionary<string, long>(StringComparer.Ordinal);
            var regexes = new List<(long, Regex)>();
            foreach (var rule in rules)
            {
                switch (rule.Match)
                {
                    case RuleMatch.Exact:
                        exact.TryAdd(rule.Value, rule.Id);
                        break;
                    case RuleMatch.Wildcard:
                        wildcard.TryAdd(rule.Value, rule.Id);
                        break;
                    case RuleMatch.Regex:
                        if (ValidateRegex(rule.Value) is null)
                            regexes.Add((rule.Id, CreateRegex(rule.Value)));
                        break;
                }
            }

            _exact = exact.ToFrozenDictionary(StringComparer.Ordinal);
            _wildcard = wildcard.ToFrozenDictionary(StringComparer.Ordinal);
            _wildcardLookup = _wildcard.GetAlternateLookup<ReadOnlySpan<char>>();
            _regexes = regexes.ToArray();
        }

        public long? Match(string name)
        {
            if (_exact.TryGetValue(name, out var id))
                return id;
            if (_wildcard.Count > 0)
            {
                ReadOnlySpan<char> suffix = name;
                while (true)
                {
                    if (_wildcardLookup.TryGetValue(suffix, out id))
                        return id;
                    var dot = suffix.IndexOf('.');
                    if (dot < 0)
                        break;
                    suffix = suffix[(dot + 1)..];
                }
            }

            foreach (var (regexId, regex) in _regexes)
                if (SafeIsMatch(regex, name))
                    return regexId;
            return null;
        }

        public IEnumerable<long> MatchAll(string name)
        {
            if (_exact.TryGetValue(name, out var id))
                yield return id;
            var suffix = name;
            while (true)
            {
                if (_wildcard.TryGetValue(suffix, out id))
                    yield return id;
                var dot = suffix.IndexOf('.');
                if (dot < 0)
                    break;
                suffix = suffix[(dot + 1)..];
            }

            foreach (var (regexId, regex) in _regexes)
                if (SafeIsMatch(regex, name))
                    yield return regexId;
        }

        private static bool SafeIsMatch(Regex regex, string name)
        {
            try
            {
                return regex.IsMatch(name);
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        }
    }
}
