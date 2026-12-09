namespace Skjold.Dns.Filtering;

public enum EntryKind
{
    /// <summary>Matches only the exact domain (plain and hosts-format entries).</summary>
    Exact,
    /// <summary>Matches the domain and every subdomain (ABP <c>||domain^</c> and <c>*.domain</c>).</summary>
    Wildcard,
    /// <summary>An ABP exception (<c>@@||domain^</c>): allows the domain and its subdomains.</summary>
    Exception,
}

public readonly record struct ListEntry(string Domain, EntryKind Kind);

public sealed class ListParseResult
{
    public List<string> Exact { get; } = [];
    public List<string> Wildcard { get; } = [];
    public List<string> Exceptions { get; } = [];
    public int InvalidLines { get; set; }
    public int TotalEntries => Exact.Count + Wildcard.Count + Exceptions.Count;
}

/// <summary>
/// Parses the list formats Pi-hole understands: hosts files, plain domain lists and
/// the DNS subset of Adblock Plus syntax.
/// </summary>
public static class ListParser
{
    public static ListParseResult Parse(TextReader reader)
    {
        var result = new ListParseResult();
        while (reader.ReadLine() is { } line)
        {
            switch (ParseLine(line, out var first, out var rest))
            {
                case LineResult.Ignored:
                    break;
                case LineResult.Invalid:
                    result.InvalidLines++;
                    break;
                case LineResult.Entries:
                    Add(result, first!.Value);
                    if (rest is not null)
                        foreach (var e in rest)
                            Add(result, e);
                    break;
            }
        }

        return result;
    }

    public static ListParseResult Parse(string content) => Parse(new StringReader(content));

    /// <summary>Parses a single line, for tests and for validating user input.</summary>
    public static IReadOnlyList<ListEntry> ParseLine(string line)
    {
        var result = ParseLine(line, out var first, out var rest);
        if (result != LineResult.Entries)
            return [];
        var list = new List<ListEntry> { first!.Value };
        if (rest is not null)
            list.AddRange(rest);
        return list;
    }

    private static void Add(ListParseResult result, ListEntry entry)
    {
        switch (entry.Kind)
        {
            case EntryKind.Exact: result.Exact.Add(entry.Domain); break;
            case EntryKind.Wildcard: result.Wildcard.Add(entry.Domain); break;
            case EntryKind.Exception: result.Exceptions.Add(entry.Domain); break;
        }
    }

    private enum LineResult { Ignored, Invalid, Entries }

    private static LineResult ParseLine(string line, out ListEntry? first, out List<ListEntry>? rest)
    {
        first = null;
        rest = null;
        var span = line.AsSpan().Trim();
        if (span.IsEmpty || span[0] is '#' or '!' or '[')
            return LineResult.Ignored;

        if (span.StartsWith("@@||"))
            return ParseAbp(span[4..], EntryKind.Exception, out first);
        if (span.StartsWith("||"))
            return ParseAbp(span[2..], EntryKind.Wildcard, out first);

        // Strip trailing comments.
        var hash = span.IndexOf('#');
        if (hash >= 0)
            span = span[..hash].TrimEnd();

        Span<Range> tokens = stackalloc Range[64];
        var count = span.SplitAny(tokens, " \t", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (count == 0)
            return LineResult.Ignored;

        var firstToken = span[tokens[0]];
        var isHosts = count > 1 && System.Net.IPAddress.TryParse(firstToken, out _);
        if (!isHosts)
        {
            if (count > 1)
                return LineResult.Invalid;
            return ParseDomain(firstToken, out first);
        }

        var any = false;
        for (var i = 1; i < count; i++)
        {
            if (ParseDomain(span[tokens[i]], out var entry) != LineResult.Entries)
                continue;
            if (!any)
            {
                first = entry;
                any = true;
            }
            else
            {
                (rest ??= []).Add(entry!.Value);
            }
        }

        // A hosts line with only ignored names (e.g. "127.0.0.1 localhost") is not an error.
        return any ? LineResult.Entries : LineResult.Ignored;
    }

    private static LineResult ParseDomain(ReadOnlySpan<char> token, out ListEntry? entry)
    {
        var kind = EntryKind.Exact;
        if (token.StartsWith("*."))
        {
            kind = EntryKind.Wildcard;
            token = token[2..];
        }

        var domain = DomainValidator.Normalize(token);
        entry = domain is null ? null : new ListEntry(domain, kind);
        return domain is null ? LineResult.Invalid : LineResult.Entries;
    }

    private static LineResult ParseAbp(ReadOnlySpan<char> body, EntryKind kind, out ListEntry? entry)
    {
        entry = null;
        var caret = body.IndexOf('^');
        if (caret < 0)
            return LineResult.Invalid;

        // Modifiers other than $important are browser-only and don't apply to DNS.
        var modifiers = body[(caret + 1)..];
        if (!modifiers.IsEmpty && !modifiers.SequenceEqual("$important"))
            return LineResult.Invalid;

        var domain = DomainValidator.Normalize(body[..caret]);
        if (domain is null)
            return LineResult.Invalid;
        entry = new ListEntry(domain, kind);
        return LineResult.Entries;
    }
}
