using System.Net;
using ARSoft.Tools.Net.Dns;
using Skjold.Dns.Protocol;

namespace Skjold.Dns.Tests;

public class DnsResponseBuilderTests
{
    [Fact]
    public void Null_address_for_A_is_0000()
    {
        var query = ArSoft.Query("ads.example.com", RecordType.A, id: 99);
        var response = ArSoft.Decode(DnsResponseBuilder.NullAddress(query, DnsQuery.Parse(query), 2));

        Assert.False(response.IsQuery);
        Assert.Equal(99, response.TransactionID);
        Assert.Equal(ReturnCode.NoError, response.ReturnCode);
        Assert.True(response.IsRecursionDesired);
        Assert.True(response.IsRecursionAllowed);
        Assert.Equal("ads.example.com.", response.Questions.Single().Name.ToString());
        var record = Assert.IsType<ARecord>(response.AnswerRecords.Single());
        Assert.Equal(IPAddress.Any, record.Address);
        Assert.Equal(2, record.TimeToLive);
        Assert.Equal("ads.example.com.", record.Name.ToString());
    }

    [Fact]
    public void Null_address_for_AAAA_is_unspecified()
    {
        var query = ArSoft.Query("ads.example.com", RecordType.Aaaa);
        var response = ArSoft.Decode(DnsResponseBuilder.NullAddress(query, DnsQuery.Parse(query), 2));
        var record = Assert.IsType<AaaaRecord>(response.AnswerRecords.Single());
        Assert.Equal(IPAddress.IPv6Any, record.Address);
    }

    [Fact]
    public void Null_address_for_other_types_is_nodata()
    {
        var query = ArSoft.Query("ads.example.com", RecordType.Https);
        var response = ArSoft.Decode(DnsResponseBuilder.NullAddress(query, DnsQuery.Parse(query), 2));
        Assert.Equal(ReturnCode.NoError, response.ReturnCode);
        Assert.Empty(response.AnswerRecords);
        Assert.Single(response.Questions);
    }

    [Fact]
    public void Nxdomain_keeps_question()
    {
        var query = ArSoft.Query("ads.example.com");
        var response = ArSoft.Decode(DnsResponseBuilder.NxDomain(query, DnsQuery.Parse(query), 2));
        Assert.Equal(ReturnCode.NxDomain, response.ReturnCode);
        Assert.Equal("ads.example.com.", response.Questions.Single().Name.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Negative_answers_carry_an_soa_with_the_ttl_to_remember_them(bool nxdomain)
    {
        var query = ArSoft.Query("ads.example.com", RecordType.Https);
        var parsed = DnsQuery.Parse(query);
        var bytes = nxdomain ? DnsResponseBuilder.NxDomain(query, parsed, 30) : DnsResponseBuilder.NullAddress(query, parsed, 30);
        var response = ArSoft.Decode(bytes);

        Assert.Equal(nxdomain ? ReturnCode.NxDomain : ReturnCode.NoError, response.ReturnCode);
        Assert.Empty(response.AnswerRecords);
        var soa = Assert.IsType<SoaRecord>(response.AuthorityRecords.Single());
        Assert.Equal("ads.example.com.", soa.Name.ToString());
        Assert.Equal("skjold.invalid.", soa.MasterName.ToString());
        Assert.Equal(30, soa.TimeToLive);
        Assert.Equal(30, soa.NegativeCachingTTL);
        // Our own reader (the one the cache uses) sees the same negative TTL.
        Assert.Equal(30u, DnsResponseInfo.Parse(bytes).NegativeTtl);
    }

    [Fact]
    public void Answers_with_records_have_no_soa_and_empty_local_answers_do()
    {
        var query = ArSoft.Query("ads.example.com");
        Assert.Empty(ArSoft.Decode(DnsResponseBuilder.NullAddress(query, DnsQuery.Parse(query), 2)).AuthorityRecords);

        var aaaa = ArSoft.Query("nas.home.example", RecordType.Aaaa);
        var empty = ArSoft.Decode(DnsResponseBuilder.Records(aaaa, DnsQuery.Parse(aaaa), [], 60, authoritative: true));
        Assert.True(empty.IsAuthoritiveAnswer);
        Assert.Equal(60, Assert.IsType<SoaRecord>(empty.AuthorityRecords.Single()).NegativeCachingTTL);
    }

    [Fact]
    public void Opt_is_echoed_only_when_the_query_had_one()
    {
        foreach (var edns in new[] { true, false })
        {
            var query = ArSoft.Query("ads.example.com", RecordType.A, edns: edns);
            var parsed = DnsQuery.Parse(query);
            foreach (var bytes in new[]
                     {
                         DnsResponseBuilder.NullAddress(query, parsed, 2),
                         DnsResponseBuilder.NxDomain(query, parsed, 2),
                         DnsResponseBuilder.Failure(query, parsed, DnsRCode.ServFail),
                         DnsResponseBuilder.Truncated(query, parsed, DnsRCode.NoError),
                     })
            {
                var response = ArSoft.Decode(bytes);
                Assert.Equal(edns, response.IsEDnsEnabled);
                if (edns)
                    Assert.Equal(DnsResponseBuilder.AdvertisedUdpPayloadSize, response.EDnsOptions!.UdpPayloadSize);
            }
        }
    }

    [Fact]
    public void Error_echoes_question_when_possible()
    {
        var query = ArSoft.Query("example.com", id: 7);
        var response = ArSoft.Decode(DnsResponseBuilder.Error(query, DnsRCode.ServFail));
        Assert.Equal(ReturnCode.ServerFailure, response.ReturnCode);
        Assert.Equal(7, response.TransactionID);
        Assert.Single(response.Questions);
    }

    [Fact]
    public void Error_for_garbage_after_header_is_header_only()
    {
        byte[] query = [0, 9, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0xFF, 0xFF];
        var response = DnsResponseBuilder.Error(query, DnsRCode.FormErr);
        Assert.Equal(DnsHeader.Size, response.Length);
        var header = DnsHeader.Read(response);
        Assert.Equal(9, header.Id);
        Assert.True(header.IsResponse);
        Assert.Equal(DnsRCode.FormErr, header.RCode);
        Assert.Equal(0, header.QdCount);
    }
}
