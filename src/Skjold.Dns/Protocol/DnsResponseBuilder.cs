using System.Buffers.Binary;
using System.Net;

namespace Skjold.Dns.Protocol;

/// <summary>Builds the few responses SkjoldDNS synthesizes itself (blocked answers and errors).</summary>
public static class DnsResponseBuilder
{
    /// <summary>
    /// A response with the query's question and the given rcode and no records.
    /// Works for malformed queries too: then only the header is echoed.
    /// </summary>
    public static byte[] Error(ReadOnlySpan<byte> query, DnsRCode rcode)
    {
        if (query.Length < DnsHeader.Size)
            return [];

        var id = DnsHeader.ReadId(query);
        var queryFlags = BinaryPrimitives.ReadUInt16BigEndian(query[2..]);
        var questionEnd = TryFindSingleQuestionEnd(query);
        var questionLength = questionEnd > 0 ? questionEnd - DnsHeader.Size : 0;

        var response = new byte[DnsHeader.Size + questionLength];
        new DnsHeader(id, ResponseFlags(queryFlags, rcode), (ushort)(questionLength > 0 ? 1 : 0), 0, 0, 0).Write(response);
        query.Slice(DnsHeader.Size, questionLength).CopyTo(response.AsSpan(DnsHeader.Size));
        return response;
    }

    /// <summary>NOERROR with no answers (NODATA).</summary>
    public static byte[] NoData(ReadOnlySpan<byte> query, DnsQuery parsed) => Answer(query, parsed, null, 0);

    public static byte[] NxDomain(ReadOnlySpan<byte> query, DnsQuery parsed)
    {
        var questionLength = parsed.Question.EndOffset - DnsHeader.Size;
        var response = new byte[DnsHeader.Size + questionLength];
        new DnsHeader(parsed.Id, ResponseFlags(parsed.Header.Flags, DnsRCode.NXDomain), 1, 0, 0, 0).Write(response);
        query[DnsHeader.Size..parsed.Question.EndOffset].CopyTo(response.AsSpan(DnsHeader.Size));
        return response;
    }

    /// <summary>
    /// The "null IP" answer: A → 0.0.0.0, AAAA → ::, anything else → NODATA.
    /// </summary>
    public static byte[] NullAddress(ReadOnlySpan<byte> query, DnsQuery parsed, uint ttl) =>
        parsed.Question.Type switch
        {
            DnsType.A when parsed.Question.Class == DnsClass.IN => Answer(query, parsed, IPAddress.Any, ttl),
            DnsType.AAAA when parsed.Question.Class == DnsClass.IN => Answer(query, parsed, IPAddress.IPv6Any, ttl),
            _ => NoData(query, parsed),
        };

    /// <summary>A response with at most one address record pointing at the question name.</summary>
    public static byte[] Answer(ReadOnlySpan<byte> query, DnsQuery parsed, IPAddress? address, uint ttl)
    {
        var questionLength = parsed.Question.EndOffset - DnsHeader.Size;
        var rdataLength = address is null ? 0 : address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 4 : 16;
        var answerLength = address is null ? 0 : 2 + 2 + 2 + 4 + 2 + rdataLength;
        var response = new byte[DnsHeader.Size + questionLength + answerLength];

        new DnsHeader(parsed.Id, ResponseFlags(parsed.Header.Flags, DnsRCode.NoError), 1, (ushort)(address is null ? 0 : 1), 0, 0)
            .Write(response);
        query[DnsHeader.Size..parsed.Question.EndOffset].CopyTo(response.AsSpan(DnsHeader.Size));

        if (address is not null)
        {
            var span = response.AsSpan(DnsHeader.Size + questionLength);
            BinaryPrimitives.WriteUInt16BigEndian(span, 0xC000 | DnsHeader.Size); // pointer to the question name
            BinaryPrimitives.WriteUInt16BigEndian(span[2..], rdataLength == 4 ? DnsType.A : DnsType.AAAA);
            BinaryPrimitives.WriteUInt16BigEndian(span[4..], DnsClass.IN);
            BinaryPrimitives.WriteUInt32BigEndian(span[6..], ttl);
            BinaryPrimitives.WriteUInt16BigEndian(span[10..], (ushort)rdataLength);
            address.TryWriteBytes(span[12..], out _);
        }

        return response;
    }

    /// <summary>One answer record: its type and already-encoded RDATA. The owner is always the question name.</summary>
    public readonly record struct Record(ushort Type, byte[] Data)
    {
        public static Record Address(IPAddress address) => new(
            address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? DnsType.A : DnsType.AAAA,
            address.GetAddressBytes());

        /// <summary>A PTR record pointing at <paramref name="name"/> (presentation format, no trailing dot).</summary>
        public static Record Pointer(string name) => new(DnsType.PTR, EncodeName(name));
    }

    /// <summary>
    /// A NOERROR response with the given records (possibly none, which is NODATA), all owned by the question name.
    /// <paramref name="authoritative"/> sets the AA bit, used for local records.
    /// </summary>
    public static byte[] Records(ReadOnlySpan<byte> query, DnsQuery parsed, IReadOnlyList<Record> records, uint ttl, bool authoritative)
    {
        var questionLength = parsed.Question.EndOffset - DnsHeader.Size;
        var size = DnsHeader.Size + questionLength + records.Sum(r => 12 + r.Data.Length);
        var response = new byte[size];

        var flags = ResponseFlags(parsed.Header.Flags, DnsRCode.NoError);
        if (authoritative)
            flags |= DnsFlags.AA;
        new DnsHeader(parsed.Id, flags, 1, (ushort)records.Count, 0, 0).Write(response);
        query[DnsHeader.Size..parsed.Question.EndOffset].CopyTo(response.AsSpan(DnsHeader.Size));

        var position = DnsHeader.Size + questionLength;
        foreach (var record in records)
        {
            var span = response.AsSpan(position);
            BinaryPrimitives.WriteUInt16BigEndian(span, 0xC000 | DnsHeader.Size);
            BinaryPrimitives.WriteUInt16BigEndian(span[2..], record.Type);
            BinaryPrimitives.WriteUInt16BigEndian(span[4..], DnsClass.IN);
            BinaryPrimitives.WriteUInt32BigEndian(span[6..], ttl);
            BinaryPrimitives.WriteUInt16BigEndian(span[10..], (ushort)record.Data.Length);
            record.Data.CopyTo(span[12..]);
            position += 12 + record.Data.Length;
        }

        return response;
    }

    /// <summary>
    /// An empty response with the TC bit set, telling a UDP client to retry over TCP.
    /// Used when a cached answer is larger than the client accepts over UDP.
    /// </summary>
    public static byte[] Truncated(ReadOnlySpan<byte> query, DnsQuery parsed, DnsRCode rcode)
    {
        var questionLength = parsed.Question.EndOffset - DnsHeader.Size;
        var response = new byte[DnsHeader.Size + questionLength];
        new DnsHeader(parsed.Id, (ushort)(ResponseFlags(parsed.Header.Flags, rcode) | DnsFlags.TC), 1, 0, 0, 0).Write(response);
        query[DnsHeader.Size..parsed.Question.EndOffset].CopyTo(response.AsSpan(DnsHeader.Size));
        return response;
    }

    /// <summary>Encodes a presentation-format name (lowercase, no trailing dot, \DDD escapes) to wire format.</summary>
    public static byte[] EncodeName(string name)
    {
        var bytes = new List<byte>(name.Length + 2);
        if (name.Length > 0)
        {
            foreach (var label in name.Split('.'))
            {
                var labelBytes = new List<byte>(label.Length);
                for (var i = 0; i < label.Length; i++)
                {
                    if (label[i] == '\\' && i + 3 < label.Length && char.IsAsciiDigit(label[i + 1]))
                    {
                        labelBytes.Add((byte)int.Parse(label.AsSpan(i + 1, 3)));
                        i += 3;
                    }
                    else
                    {
                        labelBytes.Add((byte)label[i]);
                    }
                }

                if (labelBytes.Count is 0 or > 63)
                    throw new ArgumentException($"Invalid label in '{name}'", nameof(name));
                bytes.Add((byte)labelBytes.Count);
                bytes.AddRange(labelBytes);
            }
        }

        bytes.Add(0);
        return bytes.ToArray();
    }

    private static ushort ResponseFlags(ushort queryFlags, DnsRCode rcode) =>
        (ushort)(DnsFlags.QR | (queryFlags & (DnsFlags.OpcodeMask | DnsFlags.RD | DnsFlags.CD)) | DnsFlags.RA | (ushort)rcode);

    private static int TryFindSingleQuestionEnd(ReadOnlySpan<byte> query)
    {
        try
        {
            if (BinaryPrimitives.ReadUInt16BigEndian(query[4..]) != 1)
                return -1;
            var end = DnsName.Skip(query, DnsHeader.Size) + 4;
            return end <= query.Length ? end : -1;
        }
        catch (DnsFormatException)
        {
            return -1;
        }
    }
}
