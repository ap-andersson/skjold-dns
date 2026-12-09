using Skjold.Dns.Filtering;

namespace Skjold.Dns.Tests;

public class FilterTests
{
    private static CompiledList List(long id, ListType type, string content) =>
        CompiledList.FromParseResult(id, type, ListParser.Parse(content));

    [Fact]
    public void Plain_list_entries_are_exact_matches()
    {
        var filter = new FilterSnapshot([List(1, ListType.Block, "ads.example.com")], []);
        Assert.Equal(new FilterDecision(FilterAction.Blocked, FilterSource.List, 1, "ads.example.com"), filter.Evaluate("ads.example.com"));
        Assert.Equal(FilterAction.None, filter.Evaluate("sub.ads.example.com").Action);
        Assert.Equal(FilterAction.None, filter.Evaluate("example.com").Action);
    }

    [Fact]
    public void Abp_entries_match_subdomains()
    {
        var filter = new FilterSnapshot([List(1, ListType.Block, "||ads.example.com^")], []);
        Assert.True(filter.Evaluate("ads.example.com").IsBlocked);
        Assert.True(filter.Evaluate("a.b.ads.example.com").IsBlocked);
        Assert.False(filter.Evaluate("badads.example.com").IsBlocked);
        Assert.False(filter.Evaluate("example.com").IsBlocked);
    }

    [Fact]
    public void Allow_wins_over_block()
    {
        var filter = new FilterSnapshot(
            [List(1, ListType.Block, "||example.com^"), List(2, ListType.Allow, "good.example.com")],
            [new DomainRule(10, ListType.Allow, RuleMatch.Wildcard, "cdn.example.com")]);

        Assert.True(filter.Evaluate("bad.example.com").IsBlocked);
        Assert.Equal(new FilterDecision(FilterAction.Allowed, FilterSource.List, 2, "good.example.com"), filter.Evaluate("good.example.com"));
        Assert.Equal(new FilterDecision(FilterAction.Allowed, FilterSource.Rule, 10, "img.cdn.example.com"), filter.Evaluate("img.cdn.example.com"));
    }

    [Fact]
    public void Exceptions_inside_block_lists_allow()
    {
        var filter = new FilterSnapshot([List(1, ListType.Block, "||example.com^\n@@||ok.example.com^")], []);
        Assert.True(filter.Evaluate("x.example.com").IsBlocked);
        Assert.Equal(FilterAction.Allowed, filter.Evaluate("ok.example.com").Action);
    }

    [Fact]
    public void Custom_rules_take_precedence_over_lists_and_report_rule_id()
    {
        var filter = new FilterSnapshot(
            [List(1, ListType.Block, "ads.example.com")],
            [
                new DomainRule(5, ListType.Block, RuleMatch.Exact, "ads.example.com"),
                new DomainRule(6, ListType.Block, RuleMatch.Regex, @"(^|\.)doubleclick\.net$"),
            ]);

        Assert.Equal(new FilterDecision(FilterAction.Blocked, FilterSource.Rule, 5, "ads.example.com"), filter.Evaluate("ads.example.com"));
        Assert.Equal(6, filter.Evaluate("stats.g.doubleclick.net").SourceId);
        Assert.Equal(6, filter.Evaluate("DOUBLECLICK.NET".ToLowerInvariant()).SourceId);
        Assert.False(filter.Evaluate("notdoubleclick.net.example").IsBlocked);
    }

    [Fact]
    public void Evaluate_all_lists_every_match()
    {
        var filter = new FilterSnapshot(
            [List(1, ListType.Block, "ads.example.com"), List(2, ListType.Block, "||example.com^")],
            [new DomainRule(9, ListType.Allow, RuleMatch.Exact, "ads.example.com")]);

        var all = filter.EvaluateAll("ads.example.com");
        Assert.Equal(3, all.Count);
        Assert.Equal(FilterAction.Allowed, all[0].Action);
        Assert.Equal(FilterAction.Allowed, filter.Evaluate("ads.example.com").Action);
    }

    [Theory]
    [InlineData(@"(?<=a)b")]
    [InlineData(@"(a)\1")]
    [InlineData(@"[")]
    public void Regex_validation_rejects_unsupported_patterns(string pattern) =>
        Assert.NotNull(FilterSnapshot.ValidateRegex(pattern));

    [Fact]
    public void Blocked_count_sums_block_lists()
    {
        var filter = new FilterSnapshot([List(1, ListType.Block, "a.com\nb.com"), List(2, ListType.Allow, "c.com")], []);
        Assert.Equal(2, filter.BlockedDomainCount);
    }
}
