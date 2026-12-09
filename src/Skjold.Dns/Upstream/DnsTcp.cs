using System.Buffers.Binary;

namespace Skjold.Dns.Upstream;

/// <summary>DNS over TCP framing: each message is prefixed by its length as a 16-bit big-endian integer.</summary>
public static class DnsTcp
{
    /// <summary>Reads one framed message, or returns null on a clean end of stream.</summary>
    public static async Task<byte[]?> ReadMessageAsync(Stream stream, CancellationToken cancellationToken)
    {
        var lengthBytes = new byte[2];
        if (!await ReadExactlyOrEndAsync(stream, lengthBytes, cancellationToken))
            return null;
        var length = BinaryPrimitives.ReadUInt16BigEndian(lengthBytes);
        var message = new byte[length];
        if (!await ReadExactlyOrEndAsync(stream, message, cancellationToken))
            throw new IOException("Connection closed in the middle of a message");
        return message;
    }

    public static async Task WriteMessageAsync(Stream stream, ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
    {
        var framed = new byte[message.Length + 2];
        BinaryPrimitives.WriteUInt16BigEndian(framed, (ushort)message.Length);
        message.CopyTo(framed.AsMemory(2));
        await stream.WriteAsync(framed, cancellationToken);
    }

    private static async Task<bool> ReadExactlyOrEndAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer[read..], cancellationToken);
            if (n == 0)
            {
                if (read == 0)
                    return false;
                throw new IOException("Connection closed in the middle of a message");
            }

            read += n;
        }

        return true;
    }
}
