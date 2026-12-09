using System.Buffers.Binary;

namespace Skjold.Dns.Protocol;

public readonly record struct DnsHeader(
    ushort Id, ushort Flags, ushort QdCount, ushort AnCount, ushort NsCount, ushort ArCount)
{
    public const int Size = 12;

    public bool IsResponse => (Flags & DnsFlags.QR) != 0;
    public bool IsTruncated => (Flags & DnsFlags.TC) != 0;
    public int Opcode => DnsFlags.Opcode(Flags);
    public DnsRCode RCode => DnsFlags.RCode(Flags);

    public static DnsHeader Read(ReadOnlySpan<byte> message)
    {
        if (message.Length < Size)
            throw new DnsFormatException("Message shorter than header");
        return new DnsHeader(
            BinaryPrimitives.ReadUInt16BigEndian(message),
            BinaryPrimitives.ReadUInt16BigEndian(message[2..]),
            BinaryPrimitives.ReadUInt16BigEndian(message[4..]),
            BinaryPrimitives.ReadUInt16BigEndian(message[6..]),
            BinaryPrimitives.ReadUInt16BigEndian(message[8..]),
            BinaryPrimitives.ReadUInt16BigEndian(message[10..]));
    }

    public void Write(Span<byte> destination)
    {
        BinaryPrimitives.WriteUInt16BigEndian(destination, Id);
        BinaryPrimitives.WriteUInt16BigEndian(destination[2..], Flags);
        BinaryPrimitives.WriteUInt16BigEndian(destination[4..], QdCount);
        BinaryPrimitives.WriteUInt16BigEndian(destination[6..], AnCount);
        BinaryPrimitives.WriteUInt16BigEndian(destination[8..], NsCount);
        BinaryPrimitives.WriteUInt16BigEndian(destination[10..], ArCount);
    }

    public static ushort ReadId(ReadOnlySpan<byte> message) => BinaryPrimitives.ReadUInt16BigEndian(message);

    public static void WriteId(Span<byte> message, ushort id) => BinaryPrimitives.WriteUInt16BigEndian(message, id);
}
