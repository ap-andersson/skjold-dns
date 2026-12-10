using System.Buffers.Binary;
using System.Net;

namespace Skjold.Dns.Protocol;

/// <summary>Builds the responses SkjoldDNS makes up itself: blocked answers, local records, errors.</summary>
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

    /// <summary>NOERROR with no answers (NODATA), with an SOA so the client may remember that for <paramref name="negativeTtl"/>.</summary>
    public static byte[] NoData(ReadOnlySpan<byte> query, DnsQuery parsed, uint negativeTtl) =>
        Build(query, parsed, ResponseFlags(parsed.Header.Flags, DnsRCode.NoError), [], 0, negativeTtl);

    /// <summary>"This name doesn't exist", with an SOA so the client may remember that for <paramref name="negativeTtl"/>.</summary>
    public static byte[] NxDomain(ReadOnlySpan<byte> query, DnsQuery parsed, uint negativeTtl) =>
        Build(query, parsed, ResponseFlags(parsed.Header.Flags, DnsRCode.NXDomain), [], 0, negativeTtl);

    /// <summary>
    /// The "null IP" answer: A → 0.0.0.0, AAAA → ::, anything else → NODATA.
    /// </summary>
    public static byte[] NullAddress(ReadOnlySpan<byte> query, DnsQuery parsed, uint ttl) =>
        parsed.Question.Type switch
        {
            DnsType.A when parsed.Question.Class == DnsClass.IN => Records(query, parsed, [Record.Address(IPAddress.Any)], ttl, authoritative: false),
            DnsType.AAAA when parsed.Question.Class == DnsClass.IN => Records(query, parsed, [Record.Address(IPAddress.IPv6Any)], ttl, authoritative: false),
            _ => NoData(query, parsed, ttl),
        };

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
    /// A NOERROR response with the given records, all owned by the question name. With none it is NODATA, and
    /// <paramref name="ttl"/> becomes the negative TTL. <paramref name="authoritative"/> sets the AA bit (local records).
    /// </summary>
    public static byte[] Records(ReadOnlySpan<byte> query, DnsQuery parsed, IReadOnlyList<Record> records, uint ttl, bool authoritative)
    {
        var flags = ResponseFlags(parsed.Header.Flags, DnsRCode.NoError);
        if (authoritative)
            flags |= DnsFlags.AA;
        return Build(query, parsed, flags, records, ttl, records.Count == 0 ? ttl : null);
    }

    /// <summary>
    /// An empty response with the TC bit set, telling a UDP client to retry over TCP.
    /// Used when an answer is larger than the client accepts over UDP.
    /// </summary>
    /// <summary>
    /// Gives an answer made for someone else's copy of the question (from the cache, or shared with an identical
    /// question) this asker's spelling of the name: "Example.COM" gets "Example.COM" back. Some resolvers
    /// randomise the case and drop answers that don't echo it (DNS 0x20).
    /// </summary>
    public static void CopyQuestionName(ReadOnlySpan<byte> query, DnsQuery parsed, Span<byte> response)
    {
        var nameEnd = parsed.Question.EndOffset - 4; // type and class follow the name
        if (response.Length < nameEnd || nameEnd <= DnsHeader.Size || DnsHeader.Read(response).QdCount == 0)
            return;
        var theirs = query[DnsHeader.Size..nameEnd];
        var ours = response[DnsHeader.Size..nameEnd];
        if (System.Text.Ascii.EqualsIgnoreCase(theirs, ours))
            theirs.CopyTo(ours);
    }

    public static byte[] Truncated(ReadOnlySpan<byte> query, DnsQuery parsed, DnsRCode rcode) =>
        Build(query, parsed, (ushort)(ResponseFlags(parsed.Header.Flags, rcode) | DnsFlags.TC), [], 0, null);

    /// <summary>An error for a query that parsed fine (SERVFAIL, NOTIMP): the question, no records, OPT if it had EDNS.</summary>
    public static byte[] Failure(ReadOnlySpan<byte> query, DnsQuery parsed, DnsRCode rcode) =>
        Build(query, parsed, ResponseFlags(parsed.Header.Flags, rcode), [], 0, null);

    /// <summary>The UDP size Skjold advertises in its own OPT records (the usual safe size, avoids fragments).</summary>
    public const ushort AdvertisedUdpPayloadSize = 1232;

    // Who "owns" the negative answers Skjold makes up. .invalid is reserved, so the names can't clash with real ones.
    private static readonly byte[] SoaMname = EncodeName("skjold.invalid");
    private static readonly byte[] SoaRname = EncodeName("hostmaster.skjold.invalid");

    /// <summary>
    /// Every response for a parsed query: header, the question, answers, an SOA in the authority section when
    /// <paramref name="negativeTtl"/> is set (RFC 2308: how long "no" may be remembered), and an OPT record when the
    /// query had one (RFC 6891: a client that speaks EDNS expects it back, or it may assume this server doesn't).
    /// </summary>
    private static byte[] Build(ReadOnlySpan<byte> query, DnsQuery parsed, ushort flags, IReadOnlyList<Record> answers, uint ttl, uint? negativeTtl)
    {
        var questionLength = parsed.Question.EndOffset - DnsHeader.Size;
        var soaLength = negativeTtl is null ? 0 : 12 + SoaMname.Length + SoaRname.Length + 20;
        var optLength = parsed.Edns is null ? 0 : 11;
        var response = new byte[DnsHeader.Size + questionLength + answers.Sum(r => 12 + r.Data.Length) + soaLength + optLength];

        new DnsHeader(parsed.Id, flags, 1, (ushort)answers.Count, (ushort)(soaLength > 0 ? 1 : 0), (ushort)(optLength > 0 ? 1 : 0))
            .Write(response);
        query[DnsHeader.Size..parsed.Question.EndOffset].CopyTo(response.AsSpan(DnsHeader.Size));

        var position = DnsHeader.Size + questionLength;
        foreach (var record in answers)
            position = WriteRecord(response, position, record.Type, ttl, record.Data);

        if (negativeTtl is { } negative)
        {
            // SOA RDATA: MNAME, RNAME, SERIAL, REFRESH, RETRY, EXPIRE, MINIMUM. Negative caching uses min(TTL, MINIMUM).
            var rdata = new byte[SoaMname.Length + SoaRname.Length + 20];
            SoaMname.CopyTo(rdata, 0);
            SoaRname.CopyTo(rdata, SoaMname.Length);
            var numbers = rdata.AsSpan(SoaMname.Length + SoaRname.Length);
            BinaryPrimitives.WriteUInt32BigEndian(numbers, 1);
            BinaryPrimitives.WriteUInt32BigEndian(numbers[4..], 3600);
            BinaryPrimitives.WriteUInt32BigEndian(numbers[8..], 600);
            BinaryPrimitives.WriteUInt32BigEndian(numbers[12..], 86400);
            BinaryPrimitives.WriteUInt32BigEndian(numbers[16..], negative);
            position = WriteRecord(response, position, DnsType.SOA, negative, rdata);
        }

        if (optLength > 0)
        {
            // OPT: root name, type 41, class = our UDP size, TTL = extended rcode/version/flags (all 0), no options.
            var span = response.AsSpan(position);
            span[0] = 0;
            BinaryPrimitives.WriteUInt16BigEndian(span[1..], DnsType.OPT);
            BinaryPrimitives.WriteUInt16BigEndian(span[3..], AdvertisedUdpPayloadSize);
        }

        return response;
    }

    /// <summary>Writes one record owned by the question name (a pointer to it) and returns the next position.</summary>
    private static int WriteRecord(byte[] response, int position, ushort type, uint ttl, byte[] data)
    {
        var span = response.AsSpan(position);
        BinaryPrimitives.WriteUInt16BigEndian(span, 0xC000 | DnsHeader.Size);
        BinaryPrimitives.WriteUInt16BigEndian(span[2..], type);
        BinaryPrimitives.WriteUInt16BigEndian(span[4..], DnsClass.IN);
        BinaryPrimitives.WriteUInt32BigEndian(span[6..], ttl);
        BinaryPrimitives.WriteUInt16BigEndian(span[10..], (ushort)data.Length);
        data.CopyTo(span[12..]);
        return position + 12 + data.Length;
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
