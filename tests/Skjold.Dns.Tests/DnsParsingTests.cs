using ARSoft.Tools.Net.Dns;
using Skjold.Dns.Protocol;

namespace Skjold.Dns.Tests;

public class DnsParsingTests
{
    [Fact]
    public void Parses_query_and_lowercases_name()
    {
        var bytes = ArSoft.Query("WWW.Example.COM", RecordType.Aaaa, id: 4242);
        var query = DnsQuery.Parse(bytes);

        Assert.Equal(4242, query.Id);
        Assert.Equal("www.example.com", query.Question.Name);
        Assert.Equal(DnsType.AAAA, query.Question.Type);
        Assert.Equal(DnsClass.IN, query.Question.Class);
        Assert.Equal(bytes.Length, query.Question.EndOffset);
    }

    [Fact]
    public void Parses_query_with_edns()
    {
        var bytes = ArSoft.Query("example.com", edns: true);
        var query = DnsQuery.Parse(bytes);
        Assert.Equal("example.com", query.Question.Name);
        Assert.Equal(1, query.Header.ArCount);
    }

    [Fact]
    public void Root_name_is_empty_string()
    {
        var bytes = ArSoft.Query(".", RecordType.Ns);
        Assert.Equal("", DnsQuery.Parse(bytes).Question.Name);
    }

    [Fact]
    public void Escapes_unusual_bytes_in_labels()
    {
        byte[] bytes =
        [
            0, 1, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0,
            3, (byte)'a', (byte)'.', 0x07, 3, (byte)'c', (byte)'o', (byte)'m', 0,
            0, 1, 0, 1,
        ];
        Assert.Equal(@"a\046\007.com", DnsQuery.Parse(bytes).Question.Name);
    }

    [Fact]
    public void Rejects_responses_and_multiple_questions()
    {
        var bytes = ArSoft.Query("example.com");
        bytes[2] |= 0x80;
        Assert.Throws<DnsFormatException>(() => DnsQuery.Parse(bytes));

        bytes = ArSoft.Query("example.com");
        bytes[5] = 2;
        Assert.Throws<DnsFormatException>(() => DnsQuery.Parse(bytes));
    }

    [Fact]
    public void Rejects_compression_loops_and_forward_pointers()
    {
        byte[] self = [0, 1, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0xC0, 12, 0, 1, 0, 1];
        Assert.Throws<DnsFormatException>(() => DnsQuery.Parse(self));

        byte[] forward = [0, 1, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0xC0, 14, 0, 0, 1, 0, 1];
        Assert.Throws<DnsFormatException>(() => DnsQuery.Parse(forward));

        byte[] intoHeader = [0, 1, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0xC0, 2, 0, 1, 0, 1];
        Assert.Throws<DnsFormatException>(() => DnsQuery.Parse(intoHeader));
    }

    [Fact]
    public void Rejects_truncated_messages()
    {
        var bytes = ArSoft.Query("example.com");
        for (var length = 0; length < bytes.Length; length++)
            Assert.Throws<DnsFormatException>(() => DnsQuery.Parse(bytes.AsSpan(0, length)));
    }

    [Fact]
    public void Rejects_names_longer_than_255_bytes()
    {
        var label = new string('a', 63);
        var name = string.Join('.', label, label, label, label); // 4*64+1 = 257 bytes on the wire
        var bytes = new List<byte> { 0, 1, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (var part in name.Split('.'))
        {
            bytes.Add((byte)part.Length);
            bytes.AddRange(part.Select(c => (byte)c));
        }

        bytes.AddRange([0, 0, 1, 0, 1]);
        Assert.Throws<DnsFormatException>(() => DnsQuery.Parse(bytes.ToArray()));
    }

    [Fact]
    public void Random_and_mutated_input_only_ever_throws_format_exceptions()
    {
        var random = new Random(1234);
        var seeds = new[]
        {
            ArSoft.Query("www.example.com"),
            ArSoft.CnameResponse(ArSoft.Query("a.example.com"), ["b.example.net", "c.example.org"], System.Net.IPAddress.Loopback),
        };

        for (var i = 0; i < 20_000; i++)
        {
            byte[] input;
            if (i % 2 == 0)
            {
                input = new byte[random.Next(0, 80)];
                random.NextBytes(input);
            }
            else
            {
                input = (byte[])seeds[i % seeds.Length].Clone();
                for (var m = 0; m < random.Next(1, 6); m++)
                    input[random.Next(input.Length)] = (byte)random.Next(256);
                if (random.Next(4) == 0)
                    input = input[..random.Next(input.Length)];
            }

            try { DnsQuery.Parse(input); } catch (DnsFormatException) { }
            try { DnsResponseInfo.Parse(input); } catch (DnsFormatException) { }
            DnsResponseBuilder.Error(input, DnsRCode.FormErr);
        }
    }

    [Fact]
    public void Reads_cname_chain_from_compressed_response()
    {
        var query = ArSoft.Query("tracker.example.com");
        var response = ArSoft.CnameResponse(query, ["edge.cdn.example.net", "ads.bad.example"], System.Net.IPAddress.Parse("10.0.0.1"));

        var info = DnsResponseInfo.Parse(response);

        Assert.Equal(DnsRCode.NoError, info.RCode);
        Assert.Equal("tracker.example.com", info.Question!.Name);
        Assert.Equal(["edge.cdn.example.net", "ads.bad.example"], info.CanonicalNames);
        Assert.Equal(3, info.AnswerCount);
    }
}
