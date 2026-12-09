namespace Skjold.Dns.Protocol;

/// <summary>
/// Reads (possibly compressed) domain names from a DNS message.
/// Names are returned in lowercase presentation format without the trailing dot ("" for the root).
/// Bytes that are not printable ASCII, and '.' or '\' inside a label, are escaped as \DDD.
/// </summary>
public static class DnsName
{
    public const int MaxWireLength = 255;
    private const int MaxPointerJumps = 64;

    /// <summary>Reads the name starting at <paramref name="offset"/> and returns the offset just after it.</summary>
    public static string Read(ReadOnlySpan<byte> message, int offset, out int nextOffset)
    {
        // Worst case every byte is escaped as \DDD.
        Span<char> buffer = stackalloc char[MaxWireLength * 4];
        var length = 0;
        var wireLength = 1; // the terminating zero byte
        var position = offset;
        var jumps = 0;
        nextOffset = -1;

        while (true)
        {
            if (position >= message.Length)
                throw new DnsFormatException("Name runs past end of message");

            var labelLength = message[position];
            switch (labelLength & 0xC0)
            {
                case 0x00:
                    break;
                case 0xC0:
                    if (position + 1 >= message.Length)
                        throw new DnsFormatException("Truncated compression pointer");
                    var target = ((labelLength & 0x3F) << 8) | message[position + 1];
                    // Only allow pointers that go strictly backwards and past the header: this rules out loops.
                    if (target >= position || target < DnsHeader.Size)
                        throw new DnsFormatException("Invalid compression pointer");
                    if (++jumps > MaxPointerJumps)
                        throw new DnsFormatException("Too many compression pointers");
                    if (nextOffset < 0)
                        nextOffset = position + 2;
                    position = target;
                    continue;
                default:
                    throw new DnsFormatException("Unsupported label type");
            }

            if (labelLength == 0)
            {
                if (nextOffset < 0)
                    nextOffset = position + 1;
                return new string(buffer[..length]);
            }

            wireLength += labelLength + 1;
            if (wireLength > MaxWireLength)
                throw new DnsFormatException("Name too long");
            if (position + 1 + labelLength > message.Length)
                throw new DnsFormatException("Label runs past end of message");

            if (length > 0)
                buffer[length++] = '.';

            foreach (var b in message.Slice(position + 1, labelLength))
            {
                if (b is >= (byte)'A' and <= (byte)'Z')
                {
                    buffer[length++] = (char)(b + 32);
                }
                else if (b > 0x20 && b < 0x7F && b != (byte)'.' && b != (byte)'\\')
                {
                    buffer[length++] = (char)b;
                }
                else
                {
                    buffer[length++] = '\\';
                    buffer[length++] = (char)('0' + b / 100);
                    buffer[length++] = (char)('0' + b / 10 % 10);
                    buffer[length++] = (char)('0' + b % 10);
                }
            }

            position += labelLength + 1;
        }
    }

    /// <summary>Returns the offset just after the name at <paramref name="offset"/> without decoding it.</summary>
    public static int Skip(ReadOnlySpan<byte> message, int offset)
    {
        var position = offset;
        while (true)
        {
            if (position >= message.Length)
                throw new DnsFormatException("Name runs past end of message");
            var labelLength = message[position];
            if ((labelLength & 0xC0) == 0xC0)
                return position + 2 <= message.Length ? position + 2 : throw new DnsFormatException("Truncated compression pointer");
            if ((labelLength & 0xC0) != 0)
                throw new DnsFormatException("Unsupported label type");
            if (labelLength == 0)
                return position + 1;
            position += labelLength + 1;
        }
    }
}
