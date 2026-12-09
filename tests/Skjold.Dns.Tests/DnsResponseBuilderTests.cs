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
        var response = ArSoft.Decode(DnsResponseBuilder.NxDomain(query, DnsQuery.Parse(query)));
        Assert.Equal(ReturnCode.NxDomain, response.ReturnCode);
        Assert.Equal("ads.example.com.", response.Questions.Single().Name.ToString());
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
