using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Skjold.Dns.Protocol;

/// <summary>Builds queries Skjold sends on its own behalf (not on behalf of a client).</summary>
public static class DnsQueryBuilder
{
    /// <summary>A recursive query with one question and a random ID.</summary>
    public static byte[] Build(string name, ushort type)
    {
        var encoded = DnsResponseBuilder.EncodeName(name);
        var message = new byte[DnsHeader.Size + encoded.Length + 4];
        var id = (ushort)RandomNumberGenerator.GetInt32(ushort.MaxValue + 1);
        new DnsHeader(id, DnsFlags.RD, 1, 0, 0, 0).Write(message);
        encoded.CopyTo(message, DnsHeader.Size);
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(DnsHeader.Size + encoded.Length), type);
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(DnsHeader.Size + encoded.Length + 2), DnsClass.IN);
        return message;
    }
}
