namespace Skjold.Dns.Filtering;

public enum ListType
{
    Block = 0,
    Allow = 1,
}

public enum RuleMatch
{
    /// <summary>Only the exact domain.</summary>
    Exact = 0,
    /// <summary>The domain and all its subdomains.</summary>
    Wildcard = 1,
    /// <summary>A .NET regular expression (NonBacktracking, case-insensitive) matched against the full name.</summary>
    Regex = 2,
}

/// <summary>A user-defined allow or block rule.</summary>
public sealed record DomainRule(long Id, ListType Type, RuleMatch Match, string Value);

/// <summary>What the filter decided about a name and why.</summary>
public enum FilterAction
{
    None = 0,
    Allowed = 1,
    Blocked = 2,
}

public enum FilterSource
{
    None = 0,
    /// <summary>A subscribed list (adlist). <see cref="FilterDecision.SourceId"/> is the list id.</summary>
    List = 1,
    /// <summary>A custom rule. <see cref="FilterDecision.SourceId"/> is the rule id.</summary>
    Rule = 2,
    /// <summary>A local DNS record (only in the query log). The id is the record id.</summary>
    LocalRecord = 3,
    /// <summary>One of the checks in <see cref="Server.SpecialNames"/>. The id says which.</summary>
    BuiltIn = 4,
}

public readonly record struct FilterDecision(FilterAction Action, FilterSource Source, long SourceId)
{
    public static readonly FilterDecision NoMatch = new(FilterAction.None, FilterSource.None, 0);
    public bool IsBlocked => Action == FilterAction.Blocked;
}
