using System.Buffers.Binary;

namespace Skjold.Dns.Protocol;

/// <summary>The single question of a query.</summary>
/// <param name="Name">Lowercase name without trailing dot.</param>
/// <param name="EndOffset">Offset just after the question section in the original message.</param>
public sealed record DnsQuestion(string Name, ushort Type, ushort Class, int EndOffset)
{
    public string TypeName => DnsType.ToName(Type);

    public static DnsQuestion Read(ReadOnlySpan<byte> message, int offset)
    {
        var name = DnsName.Read(message, offset, out var position);
        if (position + 4 > message.Length)
            throw new DnsFormatException("Truncated question");
        var type = BinaryPrimitives.ReadUInt16BigEndian(message[position..]);
        var cls = BinaryPrimitives.ReadUInt16BigEndian(message[(position + 2)..]);
        return new DnsQuestion(name, type, cls, position + 4);
    }
}

/// <summary>EDNS(0) details from a query's OPT record.</summary>
/// <param name="UdpPayloadSize">Largest UDP response the client accepts (at least 512).</param>
/// <param name="DnssecOk">The DO bit: the client wants DNSSEC records.</param>
public readonly record struct EdnsInfo(ushort UdpPayloadSize, bool DnssecOk);

/// <summary>A parsed incoming query.</summary>
/// <param name="Edns">The OPT record's details, or null when the query has no EDNS.</param>
public sealed record DnsQuery(DnsHeader Header, DnsQuestion Question, EdnsInfo? Edns = null)
{
    public const int DefaultUdpPayloadSize = 512;

    public ushort Id => Header.Id;

    /// <summary>Largest response that may be sent to this client over UDP.</summary>
    public int MaxUdpResponseSize => Math.Max(DefaultUdpPayloadSize, (int)(Edns?.UdpPayloadSize ?? DefaultUdpPayloadSize));

    public bool CheckingDisabled => (Header.Flags & DnsFlags.CD) != 0;

    /// <summary>
    /// Parses a query. Throws <see cref="DnsFormatException"/> when the message is malformed or
    /// isn't a standard query with exactly one question.
    /// </summary>
    public static DnsQuery Parse(ReadOnlySpan<byte> message)
    {
        var header = DnsHeader.Read(message);
        if (header.IsResponse)
            throw new DnsFormatException("Message is a response");
        if (header.QdCount != 1)
            throw new DnsFormatException("Expected exactly one question");
        var question = DnsQuestion.Read(message, DnsHeader.Size);
        return new DnsQuery(header, question, TryReadEdns(message, header, question.EndOffset));
    }

    /// <summary>
    /// Looks for an OPT record after the question. Anything odd there is ignored (treated as no EDNS):
    /// we only need it for the cache key and response sizes, and upstream sees the raw query anyway.
    /// </summary>
    private static EdnsInfo? TryReadEdns(ReadOnlySpan<byte> message, DnsHeader header, int offset)
    {
        try
        {
            var records = header.AnCount + header.NsCount + header.ArCount;
            var position = offset;
            for (var i = 0; i < records; i++)
            {
                position = DnsName.Skip(message, position);
                if (position + 10 > message.Length)
                    return null;
                var type = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(message[position..]);
                if (type == DnsType.OPT)
                {
                    var udpSize = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(message[(position + 2)..]);
                    var flags = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(message[(position + 6)..]);
                    return new EdnsInfo(Math.Max(udpSize, (ushort)DefaultUdpPayloadSize), (flags & 0x8000) != 0);
                }

                var rdLength = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(message[(position + 8)..]);
                position += 10 + rdLength;
            }
        }
        catch (DnsFormatException)
        {
        }

        return null;
    }
}
