using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Skjold.Dns.Local;
using Skjold.Dns.Protocol;
using Skjold.Dns.Server;
using Skjold.Dns.Upstream;
using Skjold.Server.Services;

namespace Skjold.Server.Tests;

public sealed class ClientNamesTests
{
    private static readonly UpstreamServer Router = new(new IPEndPoint(IPAddress.Parse("192.168.1.1"), 53));
    private static readonly UpstreamServer Cloudflare = new(new IPEndPoint(IPAddress.Parse("1.1.1.1"), 53));

    private readonly FakeTimeProvider _time = new();
    private readonly LocalRecordEngine _local = new();
    private readonly FakeRouter _router = new();

    public ClientNamesTests() =>
        _local.Swap(new LocalRecordSet([
            new LocalRecord(1, "nucbox.home.example", IPAddress.Parse("192.168.1.11")),
            new LocalRecord(2, "unifi.home.example", IPAddress.Parse("192.168.1.11")),
        ]));

    [Fact]
    public async Task Names_come_from_local_records_and_the_router()
    {
        _router.Names["192.168.1.11"] = ["nucbox.home.example"];
        _router.Names["192.168.1.50"] = ["phone.home.example"];
        var names = Create(Cloudflare, Router);

        var found = await names.NamesAsync(["192.168.1.11", "192.168.1.50", "192.168.1.99", ""], TestContext.Current.CancellationToken);

        Assert.Equal(["nucbox.home.example", "unifi.home.example"], found["192.168.1.11"]); // no duplicate from the router
        Assert.Equal(["phone.home.example"], found["192.168.1.50"]);
        Assert.False(found.ContainsKey("192.168.1.99"));
        Assert.All(_router.Offered, servers => Assert.Equal([Router], servers)); // never the public upstream
    }

    [Fact]
    public async Task With_only_public_upstreams_only_local_records_are_used_and_nothing_is_sent()
    {
        var names = Create(Cloudflare);
        var found = await names.NamesAsync(["192.168.1.11", "192.168.1.50"], TestContext.Current.CancellationToken);

        Assert.Equal(["nucbox.home.example", "unifi.home.example"], found["192.168.1.11"]);
        Assert.Single(found);
        Assert.Empty(_router.Offered);
    }

    [Fact]
    public async Task Answers_are_remembered_and_searchable()
    {
        _router.Names["192.168.1.50"] = ["phone.home.example"];
        var names = Create(Router);
        var token = TestContext.Current.CancellationToken;

        await names.NamesAsync(["192.168.1.50"], token);
        await names.NamesAsync(["192.168.1.50"], token);
        Assert.Equal(1, _router.AskedAbout("192.168.1.50"));

        Assert.Equal(["192.168.1.50"], await names.MatchingAsync(["192.168.1.11", "192.168.1.50"], "PHONE", token));
        Assert.Equal(["192.168.1.11"], await names.MatchingAsync(["192.168.1.11", "192.168.1.50"], "unifi", token));

        _time.Advance(TimeSpan.FromHours(2));
        await names.NamesAsync(["192.168.1.50"], token);
        Assert.Equal(2, _router.AskedAbout("192.168.1.50")); // asked again once the answer is old
    }

    private ClientNames Create(params UpstreamServer[] upstreams) =>
        new(_local, new StaticDnsSettingsProvider(new DnsSettings { Upstreams = upstreams }), _router, _time, NullLogger<ClientNames>.Instance);

    /// <summary>Answers reverse lookups from <see cref="Names"/>, like a router that knows its DHCP leases.</summary>
    private sealed class FakeRouter : IUpstreamForwarder
    {
        public Dictionary<string, string[]> Names { get; } = [];
        public List<UpstreamServer[]> Offered { get; } = [];
        private readonly List<string> _questions = [];

        public int AskedAbout(string address)
        {
            lock (Offered)
                return _questions.Count(q => q == LocalRecordSet.ReverseName(IPAddress.Parse(address)));
        }

        public Task<UpstreamResponse?> ForwardAsync(ReadOnlyMemory<byte> query, DnsQuery parsed, IReadOnlyList<UpstreamServer> servers,
            bool clientUsesTcp, TimeSpan timeout, CancellationToken cancellationToken)
        {
            lock (Offered)
            {
                Offered.Add(servers.ToArray());
                _questions.Add(parsed.Question.Name);
            }
            var address = Names.Keys.FirstOrDefault(a => LocalRecordSet.ReverseName(IPAddress.Parse(a)) == parsed.Question.Name);
            var records = address is null ? [] : Names[address].Select(DnsResponseBuilder.Record.Pointer).ToArray();
            var response = DnsResponseBuilder.Records(query.Span, parsed, records, 60, authoritative: false);
            return Task.FromResult<UpstreamResponse?>(new UpstreamResponse(response, servers[0]));
        }
    }
}
