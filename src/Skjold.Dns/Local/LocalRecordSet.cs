using System.Collections.Frozen;
using System.Net;
using System.Net.Sockets;
using Skjold.Dns.Protocol;

namespace Skjold.Dns.Local;

/// <summary>A local name → address record (A or AAAA, depending on the address).</summary>
public sealed record LocalRecord(long Id, string Name, IPAddress Address);

/// <summary>What SkjoldDNS answers itself for a local name.</summary>
/// <param name="RecordId">The first matching record, for the query log.</param>
public sealed record LocalAnswer(IReadOnlyList<DnsResponseBuilder.Record> Records, long RecordId);

/// <summary>
/// Local A/AAAA records plus the matching reverse (PTR) names. Immutable; rebuilt and swapped on change.
/// A name with local records is answered here for every type: types without records get NODATA,
/// so a local name never leaks to the upstream.
/// </summary>
public sealed class LocalRecordSet
{
    public static readonly LocalRecordSet Empty = new([]);

    private readonly FrozenDictionary<string, Host> _forward;
    private readonly FrozenDictionary<string, (string[] Names, long Id)> _reverse;

    public LocalRecordSet(IEnumerable<LocalRecord> records)
    {
        var forward = new Dictionary<string, List<LocalRecord>>(StringComparer.Ordinal);
        var reverse = new Dictionary<string, (List<string> Names, long Id)>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            if (!forward.TryGetValue(record.Name, out var list))
                forward[record.Name] = list = [];
            if (!list.Any(r => r.Address.Equals(record.Address)))
                list.Add(record);

            var reverseName = ReverseName(record.Address);
            if (!reverse.TryGetValue(reverseName, out var names))
                reverse[reverseName] = names = ([], record.Id);
            if (!names.Names.Contains(record.Name))
                names.Names.Add(record.Name);
        }

        _forward = forward.ToFrozenDictionary(
            kv => kv.Key,
            kv => new Host(
                kv.Value.Where(r => r.Address.AddressFamily == AddressFamily.InterNetwork).Select(r => DnsResponseBuilder.Record.Address(r.Address)).ToArray(),
                kv.Value.Where(r => r.Address.AddressFamily == AddressFamily.InterNetworkV6).Select(r => DnsResponseBuilder.Record.Address(r.Address)).ToArray(),
                kv.Value[0].Id),
            StringComparer.Ordinal);
        _reverse = reverse.ToFrozenDictionary(kv => kv.Key, kv => (kv.Value.Names.ToArray(), kv.Value.Id), StringComparer.Ordinal);
        Count = forward.Sum(kv => kv.Value.Count);
    }

    public int Count { get; }

    /// <summary>Returns the local answer for the name, or null when the name isn't local.</summary>
    public LocalAnswer? Lookup(string name, ushort type)
    {
        if (_forward.TryGetValue(name, out var host))
        {
            IReadOnlyList<DnsResponseBuilder.Record> records = type switch
            {
                DnsType.A => host.V4,
                DnsType.AAAA => host.V6,
                DnsType.ANY => [.. host.V4, .. host.V6],
                _ => [],
            };
            return new LocalAnswer(records, host.FirstId);
        }

        if (_reverse.TryGetValue(name, out var reverse))
        {
            IReadOnlyList<DnsResponseBuilder.Record> records = type is DnsType.PTR or DnsType.ANY
                ? reverse.Names.Select(DnsResponseBuilder.Record.Pointer).ToArray()
                : [];
            return new LocalAnswer(records, reverse.Id);
        }

        return null;
    }

    /// <summary>The names local records give this address (its PTR answer), or none.</summary>
    public IReadOnlyList<string> NamesFor(IPAddress address) =>
        _reverse.TryGetValue(ReverseName(address), out var reverse) ? reverse.Names : [];

    /// <summary>192.168.1.5 → 5.1.168.192.in-addr.arpa; IPv6 → nibbles in reverse under ip6.arpa.</summary>
    public static string ReverseName(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return $"{bytes[3]}.{bytes[2]}.{bytes[1]}.{bytes[0]}.in-addr.arpa";

        var nibbles = new List<string>(32);
        for (var i = bytes.Length - 1; i >= 0; i--)
        {
            nibbles.Add((bytes[i] & 0xF).ToString("x"));
            nibbles.Add((bytes[i] >> 4).ToString("x"));
        }

        return string.Join('.', nibbles) + ".ip6.arpa";
    }

    private sealed record Host(DnsResponseBuilder.Record[] V4, DnsResponseBuilder.Record[] V6, long FirstId);
}

/// <summary>Holds the current <see cref="LocalRecordSet"/>; swapping is atomic.</summary>
public sealed class LocalRecordEngine
{
    private volatile LocalRecordSet _current = LocalRecordSet.Empty;
    public LocalRecordSet Current => _current;
    public void Swap(LocalRecordSet set) => _current = set;
}
