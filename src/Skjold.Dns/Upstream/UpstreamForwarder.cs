using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Skjold.Dns.Protocol;

namespace Skjold.Dns.Upstream;

public sealed record UpstreamResponse(byte[] Message, UpstreamServer Server);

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
/// Forwards queries to upstream servers, in the order <see cref="UpstreamHealth"/> picks (fastest most often,
/// skipping ones that stopped answering), moving on to the next when one fails. Every attempt uses a fresh socket
/// (random source port) and a random message ID, and the answer must echo our question.
/// </summary>
public sealed class UpstreamForwarder(ILogger<UpstreamForwarder>? logger = null, UpstreamHealth? health = null) : IUpstreamForwarder
{
    private readonly UpstreamHealth _health = health ?? new UpstreamHealth();

    /// <summary>
    /// The most room kept for one UDP answer. Answers are as large as the client allows (its EDNS size: usually
    /// 1232, sometimes 4096, 512 without EDNS), and the query goes upstream unchanged, so the upstream keeps to it.
    /// Larger answers come back truncated, or (from an upstream that ignores the limit) are fetched over TCP.
    /// </summary>
    private const int MaxUdpBuffer = 4096;
    private readonly ILogger _logger = logger ?? NullLogger<UpstreamForwarder>.Instance;

    public async Task<UpstreamResponse?> ForwardAsync(
        ReadOnlyMemory<byte> query, DnsQuery parsed, IReadOnlyList<UpstreamServer> servers,
        bool clientUsesTcp, TimeSpan timeout, CancellationToken cancellationToken)
    {
        foreach (var server in _health.Order(servers))
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                var (response, tooLarge) = await QueryUdpAsync(query, parsed, server, timeout, cancellationToken);
                if (response is not null || tooLarge)
                    _health.Answered(server, Stopwatch.GetElapsedTime(started));
                if (tooLarge || (response is not null && clientUsesTcp && DnsHeader.Read(response).IsTruncated))
                    response = await QueryTcpAsync(query, parsed, server, timeout, cancellationToken);
                if (response is null)
                {
                    _health.Failed(server, $"no answer within {timeout.TotalMilliseconds:0} ms");
                    continue;
                }

                DnsHeader.WriteId(response, parsed.Id);
                return new UpstreamResponse(response, server);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException or IOException or DnsFormatException)
            {
                _logger.LogDebug(ex, "Upstream {Server} failed for {Name}", server, parsed.Question.Name);
                _health.Failed(server, ex is OperationCanceledException ? $"no answer within {timeout.TotalMilliseconds:0} ms" : ex.Message);
            }
        }

        return null;
    }

    /// <summary>The answer, or null on timeout. TooLarge: the answer didn't fit the room the client allows (ask over TCP).</summary>
    private static async Task<(byte[]? Response, bool TooLarge)> QueryUdpAsync(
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

        var allowed = Math.Min(parsed.MaxUdpResponseSize, MaxUdpBuffer);
        var buffer = ArrayPool<byte>.Shared.Rent(allowed);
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
                    return (null, false); // timed out
                }

                var response = buffer.AsSpan(0, received);
                // A full buffer may hold a cut-off answer (the rest of the packet is dropped); fetch it whole over TCP.
                if (received > allowed || received == buffer.Length)
                {
                    if (received >= DnsHeader.Size && DnsHeader.ReadId(response) == id)
                        return (null, true);
                    continue;
                }
                if (IsMatchingResponse(response, id, parsed))
                    return (response.ToArray(), false);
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
