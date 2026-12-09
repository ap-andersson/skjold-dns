namespace Skjold.Dns.Filtering;

/// <summary>Holds the current <see cref="FilterSnapshot"/>; swapping is atomic.</summary>
public sealed class FilterEngine
{
    private volatile FilterSnapshot _current = FilterSnapshot.Empty;

    public FilterSnapshot Current => _current;

    public void Swap(FilterSnapshot snapshot) => _current = snapshot;

    public FilterDecision Evaluate(string name) => _current.Evaluate(name);
}
