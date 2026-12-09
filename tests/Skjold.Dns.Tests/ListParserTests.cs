using Skjold.Dns.Filtering;

namespace Skjold.Dns.Tests;

public class ListParserTests
{
    [Fact]
    public void Parses_hosts_format()
    {
        var result = ListParser.Parse("""
            # comment
            127.0.0.1 localhost
            ::1 localhost ip6-localhost
            0.0.0.0 ads.example.com
            0.0.0.0 Tracker.Example.com. other.example.net # trailing comment
            127.0.0.1	tabbed.example.org
            """);

        Assert.Equal(["ads.example.com", "tracker.example.com", "other.example.net", "tabbed.example.org"], result.Exact);
        Assert.Empty(result.Wildcard);
        Assert.Equal(0, result.InvalidLines);
    }

    [Fact]
    public void Parses_plain_domains_and_wildcards()
    {
        var result = ListParser.Parse("""
            ads.example.com
            *.tracking.example.com
              spaced.example.com  
            not a domain
            bad..example.com
            """);

        Assert.Equal(["ads.example.com", "spaced.example.com"], result.Exact);
        Assert.Equal(["tracking.example.com"], result.Wildcard);
        Assert.Equal(2, result.InvalidLines);
    }

    [Fact]
    public void Parses_adblock_dns_syntax()
    {
        var result = ListParser.Parse("""
            [Adblock Plus 2.0]
            ! Title: test
            ||ads.example.com^
            ||important.example.com^$important
            @@||allowed.example.com^
            ||browser-only.example.com^$third-party
            /banner/*
            """);

        Assert.Equal(["ads.example.com", "important.example.com"], result.Wildcard);
        Assert.Equal(["allowed.example.com"], result.Exceptions);
        Assert.Equal(2, result.InvalidLines);
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("192.168.1.1")]
    [InlineData("localhost")]
    [InlineData("a b")]
    [InlineData("exa mple.com")]
    [InlineData("-")]
    public void Rejects_non_domains(string line) => Assert.Empty(ListParser.ParseLine(line));
}
