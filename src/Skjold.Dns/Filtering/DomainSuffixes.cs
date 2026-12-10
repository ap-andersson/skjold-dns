namespace Skjold.Dns.Filtering;

/// <summary>
/// A name and each of its parent domains, longest first: <c>a.b.example.com</c>, <c>b.example.com</c>,
/// <c>example.com</c>, <c>com</c>. This is how wildcard entries match subdomains. Allocates nothing.
/// </summary>
internal ref struct DomainSuffixes(ReadOnlySpan<char> name)
{
    private ReadOnlySpan<char> _rest = name;
    private bool _done;

    public ReadOnlySpan<char> Current { get; private set; }

    public readonly DomainSuffixes GetEnumerator() => this;

    public bool MoveNext()
    {
        if (_done)
            return false;
        Current = _rest;
        var dot = _rest.IndexOf('.');
        if (dot < 0)
            _done = true;
        else
            _rest = _rest[(dot + 1)..];
        return true;
    }
}
