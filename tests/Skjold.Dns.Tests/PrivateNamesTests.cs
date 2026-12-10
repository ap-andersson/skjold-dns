using System.Net;
using ARSoft.Tools.Net.Dns;
using Skjold.Dns.Filtering;
using Skjold.Dns.Local;
using Skjold.Dns.Protocol;
using Skjold.Dns.Server;
using Skjold.Dns.Upstream;

namespace Skjold.Dns.Tests;

public sealed class PrivateNamesTests
{
    [Theory]
    [InlineData("50.1.168.192.in-addr.arpa", true)]
    [InlineData("168.192.in-addr.arpa", true)] // the whole zone
    [InlineData("1.43.10.10.in-addr.arpa", true)]
    [InlineData("10.in-addr.arpa", true)]
    [InlineData("1.0.16.172.in-addr.arpa", true)]
    [InlineData("1.0.31.172.in-addr.arpa", true)]
    [InlineData("1.0.32.172.in-addr.arpa", false)]
    [InlineData("5.0.254.169.in-addr.arpa", true)]
    [InlineData("1.100.100.100.in-addr.arpa", true)] // 100.64/10, e.g. Tailscale
    [InlineData("1.0.0.127.in-addr.arpa", true)]
    [InlineData("1.1.1.1.in-addr.arpa", false)]
    [InlineData("8.8.8.8.in-addr.arpa", false)]
    [InlineData("192.in-addr.arpa", false)] // includes public addresses too
    [InlineData("nas", true)] // no dot
    [InlineData("nucbox", true)]
    [InlineData("nas.home.example", false)]
    [InlineData("example.com", false)]
    [InlineData("1.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.ip6.arpa", true)] // ::1
    [InlineData("a.9.8.7.6.5.0.4.0.0.0.3.0.0.0.2.0.0.0.1.0.0.0.0.0.0.0.1.2.3.d.f.ip6.arpa", true)] // fd..
    [InlineData("1.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.8.e.f.ip6.arpa", true)] // fe80::
    [InlineData("1.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.c.e.f.ip6.arpa", false)] // fec0::
    [InlineData("1.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.8.b.d.0.1.0.0.2.ip6.arpa", false)] // 2001:db8::
    public void Recognises_questions_about_your_own_network(string name, bool expected) =>
        Assert.Equal(expected, PrivateNames.IsPrivateQuestion(name));

    [Theory]
    [InlineData("192.168.1.1", true)]
    [InlineData("10.10.43.1", true)]
    [InlineData("172.20.0.1", true)]
    [InlineData("100.100.100.100", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("fd00::53", true)]
    [InlineData("fe80::1", true)]
    [InlineData("::1", true)]
    [InlineData("1.1.1.1", false)]
    [InlineData("9.9.9.9", false)]
    [InlineData("2606:4700:4700::1111", false)]
    public void Recognises_upstreams_on_your_own_network(string address, bool expected) =>
        Assert.Equal(expected, PrivateNames.IsPrivateAddress(IPAddress.Parse(address)));

    private static readonly UpstreamServer Router = new(new IPEndPoint(IPAddress.Parse("192.168.1.1"), 53));
    private static readonly UpstreamServer Cloudflare = new(new IPEndPoint(IPAddress.Parse("1.1.1.1"), 53));

    [Fact]
    public async Task Private_questions_go_only_to_the_router()
    {
        var (processor, upstream, _) = Create([Cloudflare, Router]);
        await Ask(processor, "50.1.168.192.in-addr.arpa", RecordType.Ptr);
        await Ask(processor, "nas");
        await Ask(processor, "example.com");

        Assert.Equal([Router], upstream.Asked["50.1.168.192.in-addr.arpa"]);
        Assert.Equal([Router], upstream.Asked["nas"]);
        Assert.Equal([Cloudflare, Router], upstream.Asked["example.com"]);
    }

    [Fact]
    public async Task Without_an_upstream_on_your_network_Skjold_answers_doesnt_exist_itself()
    {
        var (processor, upstream, log) = Create([Cloudflare]);
        var answer = await Ask(processor, "50.1.168.192.in-addr.arpa", RecordType.Ptr);

        Assert.Equal(DnsRCode.NXDomain, DnsHeader.Read(answer).RCode);
        Assert.Empty(upstream.Asked);
        Assert.Equal(QueryStatus.KeptPrivate, Assert.Single(log.Entries).Status);
    }

    [Fact]
    public async Task Local_records_answer_first_and_the_setting_can_turn_it_off()
    {
        var local = new LocalRecordEngine();
        local.Swap(new LocalRecordSet([new LocalRecord(1, "nas.home.example", IPAddress.Parse("192.168.1.20"))]));
        var (processor, upstream, _) = Create([Cloudflare], local);

        var ptr = ArSoft.Decode(await Ask(processor, "20.1.168.192.in-addr.arpa", RecordType.Ptr));
        Assert.Equal("nas.home.example.", Assert.IsType<PtrRecord>(Assert.Single(ptr.AnswerRecords)).PointerDomainName.ToString());

        var (open, openUpstream, _) = Create([Cloudflare], settings: new DnsSettings { Upstreams = [Cloudflare], KeepPrivateQuestionsLocal = false });
        await Ask(open, "50.1.168.192.in-addr.arpa", RecordType.Ptr);
        Assert.Equal([Cloudflare], openUpstream.Asked["50.1.168.192.in-addr.arpa"]);
        Assert.Empty(upstream.Asked);
    }

    private static (QueryProcessor, RecordingUpstream, Log) Create(
        UpstreamServer[] upstreams, LocalRecordEngine? local = null, DnsSettings? settings = null)
    {
        var upstream = new RecordingUpstream();
        var log = new Log();
        var processor = new QueryProcessor(new FilterEngine(), new StaticDnsSettingsProvider(settings ?? new DnsSettings { Upstreams = upstreams }),
            upstream, log, localRecords: local);
        return (processor, upstream, log);
    }

    private static async Task<byte[]> Ask(QueryProcessor processor, string name, RecordType type = RecordType.A) =>
        (await processor.HandleAsync(ArSoft.Query(name, type), new DnsRequestContext("192.168.1.10", DnsProtocol.Udp),
            TestContext.Current.CancellationToken))!;

    /// <summary>Records which upstreams each question was offered, and answers "doesn't exist".</summary>
    private sealed class RecordingUpstream : IUpstreamForwarder
    {
        public Dictionary<string, UpstreamServer[]> Asked { get; } = [];

        public Task<UpstreamResponse?> ForwardAsync(ReadOnlyMemory<byte> query, DnsQuery parsed, IReadOnlyList<UpstreamServer> servers,
            bool clientUsesTcp, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Asked[parsed.Question.Name] = servers.ToArray();
            var response = ArSoft.Decode(query.ToArray()).CreateResponseInstance();
            response.ReturnCode = ReturnCode.NxDomain;
            return Task.FromResult<UpstreamResponse?>(new UpstreamResponse(ArSoft.Encode(response), servers[0]));
        }
    }

    private sealed class Log : IQueryLogSink
    {
        public List<QueryLogEntry> Entries { get; } = [];
        public void Write(QueryLogEntry entry) => Entries.Add(entry);
    }
}
