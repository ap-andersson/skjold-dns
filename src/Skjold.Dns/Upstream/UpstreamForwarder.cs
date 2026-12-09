using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Skjold.Dns.Protocol;

namespace Skjold.Dns.Upstream;

public sealed record UpstreamResponse(byte[] Message, UpstreamServer Server, TimeSpan Elapsed);

public interface IUpstreamForwarder
{
    /// <summary>
    /// Sends the query to the first upstream that answers. Returns null when all fail.
    /// The returned message carries the client's original ID.
    /// </summary>
    Task<UpstreamResponse?> ForwardAsync(
        ReadOnlyMemory<byte> query, DnsQuery parsed, IReadOnlyList<UpstreamServer> servers,
        bool clientUsesTcp, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>
/// Forwards queries to upstream servers in order (failover). Every attempt uses a fresh socket
/// (random source port) and a random message ID, and the answer must echo our question.
/// </summary>
public sealed class UpstreamForwarder(ILogger<UpstreamForwarder>? logger = null) : IUpstreamForwarder
{
    private const int MaxUdpResponse = 65535;
    private readonly ILogger _logger = logger ?? NullLogger<UpstreamForwarder>.Instance;

    public async Task<UpstreamResponse?> ForwardAsync(
        ReadOnlyMemory<byte> query, DnsQuery parsed, IReadOnlyList<UpstreamServer> servers,
        bool clientUsesTcp, TimeSpan timeout, CancellationToken cancellationToken)
    {
        foreach (var server in servers)
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                var response = await QueryUdpAsync(query, parsed, server, timeout, cancellationToken);
                if (response is not null && clientUsesTcp && DnsHeader.Read(response).IsTruncated)
                    response = await QueryTcpAsync(query, parsed, server, timeout, cancellationToken);
                if (response is null)
                    continue;

                DnsHeader.WriteId(response, parsed.Id);
                return new UpstreamResponse(response, server, stopwatch.Elapsed);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException or IOException or DnsFormatException)
            {
                _logger.LogDebug(ex, "Upstream {Server} failed for {Name}", server, parsed.Question.Name);
            }
        }

        return null;
    }

    private static async Task<byte[]?> QueryUdpAsync(
        ReadOnlyMemory<byte> query, DnsQuery parsed, UpstreamServer server, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        using var socket = new Socket(server.EndPoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        await socket.ConnectAsync(server.EndPoint, timeoutCts.Token);

        var id = RandomId();
        var outgoing = query.ToArray();
        DnsHeader.WriteId(outgoing, id);
        await socket.SendAsync(outgoing, SocketFlags.None, timeoutCts.Token);

        var buffer = ArrayPool<byte>.Shared.Rent(MaxUdpResponse);
        try
        {
            while (true)
            {
                int received;
                try
                {
                    received = await socket.ReceiveAsync(buffer, SocketFlags.None, timeoutCts.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return null; // timed out
                }

                var response = buffer.AsSpan(0, received);
                if (IsMatchingResponse(response, id, parsed))
                    return response.ToArray();
                // Otherwise: a stray or spoofed packet, keep waiting.
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<byte[]?> QueryTcpAsync(
        ReadOnlyMemory<byte> query, DnsQuery parsed, UpstreamServer server, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        using var socket = new Socket(server.EndPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(server.EndPoint, timeoutCts.Token);
            await using var stream = new NetworkStream(socket, ownsSocket: false);

            var id = RandomId();
            var outgoing = new byte[query.Length + 2];
            BinaryPrimitives.WriteUInt16BigEndian(outgoing, (ushort)query.Length);
            query.Span.CopyTo(outgoing.AsSpan(2));
            DnsHeader.WriteId(outgoing.AsSpan(2), id);
            await stream.WriteAsync(outgoing, timeoutCts.Token);

            var response = await DnsTcp.ReadMessageAsync(stream, timeoutCts.Token);
            return response is not null && IsMatchingResponse(response, id, parsed) ? response : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static bool IsMatchingResponse(ReadOnlySpan<byte> response, ushort id, DnsQuery parsed)
    {
        try
        {
            var header = DnsHeader.Read(response);
            if (header.Id != id || !header.IsResponse)
                return false;
            // Some servers omit the question on errors like FORMERR/REFUSED; accept those.
            if (header.QdCount == 0)
                return header.RCode != DnsRCode.NoError;
            var question = DnsQuestion.Read(response, DnsHeader.Size);
            return question.Type == parsed.Question.Type
                   && question.Class == parsed.Question.Class
                   && question.Name == parsed.Question.Name;
        }
        catch (DnsFormatException)
        {
            return false;
        }
    }

    private static ushort RandomId() => (ushort)RandomNumberGenerator.GetInt32(0, 65536);
}
