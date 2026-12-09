using System.Net;
using Skjold.Dns.Local;
using Skjold.Dns.Protocol;

namespace Skjold.Dns.Tests;

public class LocalRecordTests
{
    private readonly LocalRecordSet _set = new([
        new LocalRecord(1, "nas.home.example", IPAddress.Parse("10.0.0.5")),
        new LocalRecord(2, "nas.home.example", IPAddress.Parse("10.0.0.6")),
        new LocalRecord(3, "nas.home.example", IPAddress.Parse("2001:db8::5")),
        new LocalRecord(4, "unifi", IPAddress.Parse("10.0.0.11")),
        new LocalRecord(5, "alias.home.example", IPAddress.Parse("10.0.0.5")),
    ]);

    [Fact]
    public void Answers_a_and_aaaa_and_nodata_for_other_types()
    {
        Assert.Equal(2, _set.Lookup("nas.home.example", DnsType.A)!.Records.Count);
        Assert.Single(_set.Lookup("nas.home.example", DnsType.AAAA)!.Records);
        Assert.Empty(_set.Lookup("nas.home.example", DnsType.MX)!.Records);
        Assert.Empty(_set.Lookup("unifi", DnsType.AAAA)!.Records);
        Assert.Equal(1, _set.Lookup("nas.home.example", DnsType.A)!.RecordId);
        Assert.Null(_set.Lookup("other.home.example", DnsType.A));
        Assert.Null(_set.Lookup("sub.nas.home.example", DnsType.A));
    }

    [Fact]
    public void Answers_reverse_lookups_with_every_name()
    {
        var ptr = _set.Lookup("5.0.0.10.in-addr.arpa", DnsType.PTR)!;
        Assert.Equal(2, ptr.Records.Count);
        Assert.All(ptr.Records, r => Assert.Equal(DnsType.PTR, r.Type));
        Assert.NotNull(_set.Lookup(LocalRecordSet.ReverseName(IPAddress.Parse("2001:db8::5")), DnsType.PTR));
    }

    [Theory]
    [InlineData("192.168.1.5", "5.1.168.192.in-addr.arpa")]
    [InlineData("2001:db8::1", "1.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.8.b.d.0.1.0.0.2.ip6.arpa")]
    public void Builds_reverse_names(string address, string expected) =>
        Assert.Equal(expected, LocalRecordSet.ReverseName(IPAddress.Parse(address)));

    [Fact]
    public void Encodes_names_for_ptr_data()
    {
        Assert.Equal([3, (byte)'n', (byte)'a', (byte)'s', 0], DnsResponseBuilder.EncodeName("nas"));
        Assert.Equal([0], DnsResponseBuilder.EncodeName(""));
    }
}
