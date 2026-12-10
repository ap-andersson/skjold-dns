using System.Buffers.Binary;

namespace Skjold.Dns.Protocol;

/// <summary>
/// A summary of an upstream response: what filtering, caching and logging need.
/// </summary>
/// <param name="CanonicalNames">Every CNAME target in the answer section, in order.</param>
/// <param name="PointerNames">Every PTR target in the answer section, in order (names for a reverse lookup).</param>
/// <param name="TtlOffsets">Offset of the TTL field of every record except OPT, for rewriting TTLs in cached copies.</param>
/// <param name="MinTtl">Smallest TTL among answer records, or null when there are none.</param>
/// <param name="NegativeTtl">For NXDOMAIN/NODATA: min(SOA TTL, SOA MINIMUM) from the authority section (RFC 2308), else null.</param>
public sealed record DnsResponseInfo(
    DnsHeader Header, DnsQuestion? Question, IReadOnlyList<string> CanonicalNames, int AnswerCount,
    IReadOnlyList<int> TtlOffsets, uint? MinTtl, uint? NegativeTtl, IReadOnlyList<string> PointerNames)
{
    public DnsRCode RCode => Header.RCode;

    public static DnsResponseInfo Parse(ReadOnlySpan<byte> message)
    {
        var header = DnsHeader.Read(message);
        var position = DnsHeader.Size;
        DnsQuestion? question = null;

        for (var i = 0; i < header.QdCount; i++)
        {
            var q = DnsQuestion.Read(message, position);
            question ??= q;
            position = q.EndOffset;
        }

        List<string>? cnames = null;
        List<string>? pointers = null;
        var ttlOffsets = new List<int>();
        uint? minTtl = null;
        uint? negativeTtl = null;
        var total = header.AnCount + header.NsCount + header.ArCount;

        for (var i = 0; i < total; i++)
        {
            var section = i < header.AnCount ? 0 : i < header.AnCount + header.NsCount ? 1 : 2;
            position = DnsName.Skip(message, position);
            if (position + 10 > message.Length)
                throw new DnsFormatException("Truncated resource record");
            var type = BinaryPrimitives.ReadUInt16BigEndian(message[position..]);
            var ttl = BinaryPrimitives.ReadUInt32BigEndian(message[(position + 4)..]);
            var rdLength = BinaryPrimitives.ReadUInt16BigEndian(message[(position + 8)..]);
            var rdata = position + 10;
            if (rdata + rdLength > message.Length)
                throw new DnsFormatException("Resource record data runs past end of message");

            if (type != DnsType.OPT)
            {
                ttlOffsets.Add(position + 4);
                // TTLs with the top bit set are treated as 0 (RFC 2181 §8).
                if (ttl > int.MaxValue)
                    ttl = 0;
            }

            if (section == 0)
            {
                minTtl = minTtl is null ? ttl : Math.Min(minTtl.Value, ttl);
                if (type == DnsType.CNAME)
                    (cnames ??= []).Add(DnsName.Read(message, rdata, out _));
                else if (type == DnsType.PTR)
                    (pointers ??= []).Add(DnsName.Read(message, rdata, out _));
            }
            else if (section == 1 && type == DnsType.SOA && negativeTtl is null)
            {
                // SOA RDATA: MNAME, RNAME, then SERIAL REFRESH RETRY EXPIRE MINIMUM (5 x 32 bit).
                var fixedPart = DnsName.Skip(message, DnsName.Skip(message, rdata));
                if (fixedPart + 20 <= rdata + rdLength)
                    negativeTtl = Math.Min(ttl, BinaryPrimitives.ReadUInt32BigEndian(message[(fixedPart + 16)..]));
            }

            position = rdata + rdLength;
        }

        return new DnsResponseInfo(header, question, cnames ?? (IReadOnlyList<string>)[], header.AnCount, ttlOffsets, minTtl, negativeTtl,
            pointers ?? (IReadOnlyList<string>)[]);
    }
}
