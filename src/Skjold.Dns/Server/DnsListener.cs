using System.Buffers;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Skjold.Dns.Protocol;
using Skjold.Dns.Upstream;

namespace Skjold.Dns.Server;

public sealed record DnsListenerOptions
{
    /// <summary>Address to bind. <see cref="IPAddress.IPv6Any"/> listens dual-stack on IPv4 and IPv6.</summary>
    public IPAddress Address { get; init; } = IPAddress.IPv6Any;
    public int Port { get; init; } = 53;
    /// <summary>
    /// Most queries handled at once (mostly ones waiting for an upstream). Read for every query, so a new value
    /// applies right away. When full, new UDP queries are dropped and TCP queries get SERVFAIL.
    /// </summary>
    public Func<int> MaxConcurrentQueries { get; init; } = () => DnsSettings.DefaultMaxConcurrentQueries;

    /// <summary>Told when a query finds no room.</summary>
    public IDnsEvents Events { get; init; } = NoDnsEvents.Instance;
    public TimeSpan TcpIdleTimeout { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>
    /// No limit by default, like Unbound and dnsmasq: a connection closes when it's been quiet for
    /// <see cref="TcpIdleTimeout"/>. Closing a busy one makes the client lose the question it just sent.
    /// </summary>
    public int MaxQueriesPerTcpConnection { get; init; } = int.MaxValue;
}

/// <summary>Listens for DNS over UDP and TCP and hands requests to an <see cref="IDnsRequestHandler"/>.</summary>
public sealed class DnsListener(IDnsRequestHandler handler, DnsListenerOptions options, ILogger<DnsListener>? logger = null)
    : IAsyncDisposable
{
    private const int MaxUdpRequest = 4096;

    private readonly ILogger _logger = logger ?? NullLogger<DnsListener>.Instance;
    private int _inFlight;
    private readonly CancellationTokenSource _stopping = new();
    private Socket? _udp;
    private TcpListener? _tcp;
    private Task? _udpLoop;
    private Task? _tcpLoop;

    /// <summary>The bound UDP endpoint (useful when <see cref="DnsListenerOptions.Port"/> is 0).</summary>
    public IPEndPoint? UdpEndPoint => _udp?.LocalEndPoint as IPEndPoint;
    public IPEndPoint? TcpEndPoint => _tcp?.LocalEndpoint as IPEndPoint;

    public void Start()
    {
        var address = options.Address;
        var dualMode = address.Equals(IPAddress.IPv6Any) && Socket.OSSupportsIPv6;
        if (address.Equals(IPAddress.IPv6Any) && !Socket.OSSupportsIPv6)
            address = IPAddress.Any;

        _udp = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        if (dualMode)
            _udp.DualMode = true;
        _udp.Bind(new IPEndPoint(address, options.Port));

        // When the UDP port was picked by the OS (port 0), use the same one for TCP.
        var port = ((IPEndPoint)_udp.LocalEndPoint!).Port;
        _tcp = new TcpListener(address, port);
        if (dualMode)
            _tcp.Server.DualMode = true;
        _tcp.Start();

        _logger.LogInformation("DNS listening on {Address} port {Port} (UDP and TCP)", address, port);
        _udpLoop = Task.Run(UdpLoopAsync);
        _tcpLoop = Task.Run(TcpLoopAsync);
    }

    private async Task UdpLoopAsync()
    {
        var socket = _udp!;
        var anyEndPoint = new IPEndPoint(socket.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        var token = _stopping.Token;

        while (!token.IsCancellationRequested)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(MaxUdpRequest);
            SocketReceiveFromResult result;
            try
            {
                result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, anyEndPoint, token);
            }
            catch (OperationCanceledException)
            {
                ArrayPool<byte>.Shared.Return(buffer);
                break;
            }
            catch (SocketException ex)
            {
                // E.g. ICMP port unreachable surfacing as ConnectionReset on some platforms.
                ArrayPool<byte>.Shared.Return(buffer);
                _logger.LogDebug(ex, "UDP receive error");
                continue;
            }

            if (!TryEnter())
            {
                ArrayPool<byte>.Shared.Return(buffer);
                _logger.LogWarning("Dropping UDP query: too many queries in flight");
                options.Events.ListenerFull();
                continue;
            }

            var remote = (IPEndPoint)result.RemoteEndPoint;
            _ = HandleUdpAsync(socket, buffer, result.ReceivedBytes, remote, token);
        }
    }

    private async Task HandleUdpAsync(Socket socket, byte[] buffer, int length, IPEndPoint remote, CancellationToken token)
    {
        try
        {
            var context = new DnsRequestContext(ClientName(remote.Address), DnsProtocol.Udp);
            var response = await handler.HandleAsync(buffer.AsMemory(0, length), context, token);
            if (response is { Length: > 0 })
                await socket.SendToAsync(response, SocketFlags.None, remote, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error handling UDP query from {Client}", remote);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            Interlocked.Decrement(ref _inFlight);
        }
    }

    private async Task TcpLoopAsync()
    {
        var token = _stopping.Token;
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _tcp!.AcceptTcpClientAsync(token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException ex)
            {
                _logger.LogDebug(ex, "TCP accept error");
                continue;
            }

            _ = HandleTcpAsync(client, token);
        }
    }

    /// <summary>Questions one TCP connection may have waiting at once; the next is read when one is answered.</summary>
    public const int MaxPipelinedPerTcpConnection = 16;

    /// <summary>
    /// Answers the questions on one TCP connection side by side, each as soon as it's ready (RFC 7766 pipelining):
    /// one slow name doesn't hold up the others. Resolvers and DNS-over-TLS clients send several at once.
    /// </summary>
    private async Task HandleTcpAsync(TcpClient client, CancellationToken token)
    {
        using var _ = client;
        var remote = (IPEndPoint)client.Client.RemoteEndPoint!;
        var context = new DnsRequestContext(ClientName(remote.Address), DnsProtocol.Tcp);
        using var room = new SemaphoreSlim(MaxPipelinedPerTcpConnection);
        using var writing = new SemaphoreSlim(1);
        using var closing = CancellationTokenSource.CreateLinkedTokenSource(token);
        var answering = new List<Task>();
        try
        {
            await using var stream = client.GetStream();
            try
            {
                for (long i = 0; i < options.MaxQueriesPerTcpConnection && !closing.IsCancellationRequested; i++)
                {
                    await room.WaitAsync(closing.Token);
                    byte[]? request;
                    using (var idle = CancellationTokenSource.CreateLinkedTokenSource(closing.Token))
                    {
                        idle.CancelAfter(options.TcpIdleTimeout);
                        request = await DnsTcp.ReadMessageAsync(stream, idle.Token);
                    }
                    if (request is null)
                        break;

                    answering.RemoveAll(t => t.IsCompleted);
                    answering.Add(AnswerAsync(request));
                }
            }
            catch (OperationCanceledException)
            {
                // Idle (nothing more asked) or shutdown; answer what was asked.
            }

            await Task.WhenAll(answering);

            async Task AnswerAsync(byte[] request)
            {
                try
                {
                    byte[]? response;
                    if (!TryEnter())
                    {
                        _logger.LogWarning("Answering TCP query with SERVFAIL: too many queries in flight");
                        options.Events.ListenerFull();
                        response = DnsResponseBuilder.Error(request, DnsRCode.ServFail) is { Length: > 0 } busy ? busy : null;
                    }
                    else
                    {
                        try
                        {
                            response = await handler.HandleAsync(request, context, token);
                        }
                        finally
                        {
                            Interlocked.Decrement(ref _inFlight);
                        }
                    }

                    if (response is null)
                    {
                        closing.Cancel(); // garbage: hang up after the answers already on their way
                        return;
                    }

                    await writing.WaitAsync(token);
                    try
                    {
                        await DnsTcp.WriteMessageAsync(stream, response, token);
                    }
                    finally
                    {
                        writing.Release();
                    }
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
                {
                    closing.Cancel(); // the client hung up, or shutdown
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Error answering a TCP query from {Client}", remote);
                    closing.Cancel();
                }
                finally
                {
                    room.Release();
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException)
        {
            // Client hang-up or shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error handling TCP connection from {Client}", remote);
        }
    }

    /// <summary>Takes one of the in-flight places, if one is free.</summary>
    private bool TryEnter()
    {
        if (Interlocked.Increment(ref _inFlight) <= options.MaxConcurrentQueries())
            return true;
        Interlocked.Decrement(ref _inFlight);
        return false;
    }

    private static string ClientName(IPAddress address) =>
        (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();

    private int _disposed;

    /// <summary>Stops listening. Safe to call more than once (the host may stop its services twice when shutting down).</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;
        await _stopping.CancelAsync();
        _udp?.Dispose();
        _tcp?.Stop();
        foreach (var loop in new[] { _udpLoop, _tcpLoop })
        {
            if (loop is null)
                continue;
            try
            {
                await loop;
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
        }

        _stopping.Dispose();
    }
}
