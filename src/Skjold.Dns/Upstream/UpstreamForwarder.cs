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
        // A SERVFAIL or REFUSED is that server's trouble (a broken zone it can't validate, a server that won't
        // serve us); another upstream may answer properly. Kept in case none does.
        UpstreamResponse? refusal = null;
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
                    await TimedOutAsync(server, Stopwatch.GetElapsedTime(started), timeout);
                    continue;
                }

                DnsHeader.WriteId(response, parsed.Id);
                var answer = new UpstreamResponse(response, server);
                if (DnsHeader.Read(response).RCode is DnsRCode.ServFail or DnsRCode.Refused)
                {
                    refusal ??= answer;
                    continue;
                }

                return answer;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException or IOException or DnsFormatException)
            {
                _logger.LogDebug(ex, "Upstream {Server} failed for {Name}", server, parsed.Question.Name);
                if (ex is OperationCanceledException)
                    await TimedOutAsync(server, Stopwatch.GetElapsedTime(started), timeout);
                else
                    _health.Failed(server, ex.Message, Stopwatch.GetElapsedTime(started));
            }
        }

        return refusal;
    }

    /// <summary>
    /// A question got no answer. If nothing else came from that upstream meanwhile, it's asked something every
    /// server answers at once (the root's name servers) before it counts as down: a resolver chasing a dead domain
    /// is slow on that name, not down, even when nothing else was asked. Checks of one server at once share one question.
    /// </summary>
    private async Task TimedOutAsync(UpstreamServer server, TimeSpan waited, TimeSpan timeout)
    {
        if (!_health.AnsweredWithin(server, waited))
        {
            var check = _checks.GetOrAdd(server, s => new Lazy<Task>(() => CheckAsync(s, timeout)));
            await check.Value;
        }

        _health.Failed(server, $"no answer within {timeout.TotalMilliseconds:0} ms", waited);
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<UpstreamServer, Lazy<Task>> _checks = new();

    private async Task CheckAsync(UpstreamServer server, TimeSpan timeout)
    {
        try
        {
            var started = Stopwatch.GetTimestamp();
            var (response, tooLarge) = await QueryUdpAsync(RootQuery, DnsQuery.Parse(RootQuery), server, Min(timeout, TimeSpan.FromSeconds(1)), CancellationToken.None);
            if (response is not null || tooLarge)
                _health.Answered(server, Stopwatch.GetElapsedTime(started));
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or IOException or DnsFormatException)
        {
            // Down after all.
        }
        finally
        {
            _checks.TryRemove(server, out _);
        }
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    /// <summary>". NS" with recursion desired: any resolver has the answer at hand.</summary>
    private static readonly byte[] RootQuery = [0, 0, 0x01, 0x00, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, (byte)DnsType.NS, 0, 1];

    /// <summary>
    /// The answer, or null on timeout. TooLarge: the answer didn't fit the room the client allows (ask over TCP).
    /// With no answer halfway through the timeout the question is sent once more, as other resolvers do: a lost
    /// UDP packet then costs a moment instead of the whole timeout.
    /// </summary>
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
        using var resendCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token);
        var resend = Task.Delay(timeout / 2, resendCts.Token);
        try
        {
            while (true)
            {
                int received;
                try
                {
                    var receiving = socket.ReceiveAsync(buffer, SocketFlags.None, timeoutCts.Token).AsTask();
                    if (!resend.IsCompleted && await Task.WhenAny(receiving, resend) == resend && !receiving.IsCompleted
                        && resend.IsCompletedSuccessfully)
                    {
                        try
                        {
                            await socket.SendAsync(outgoing, SocketFlags.None, timeoutCts.Token); // same ID: either answer will do
                        }
                        catch (SocketException)
                        {
                            // The first one is still out there; keep waiting for it.
                        }
                    }
                    received = await receiving;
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
                // Otherwise: a stray or spoofed packet (or the second answer to a resent question), keep waiting.
            }
        }
        finally
        {
            resendCts.Cancel();
            socket.Dispose(); // ends any receive still running before its buffer goes back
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
