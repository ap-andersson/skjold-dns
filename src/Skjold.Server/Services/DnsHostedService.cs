using System.Net;
using Microsoft.Extensions.Options;
using Skjold.Dns.Server;
using Skjold.Server.Configuration;

namespace Skjold.Server.Services;

/// <summary>Runs the UDP/TCP DNS listener for the lifetime of the app.</summary>
public sealed class DnsHostedService(
    QueryProcessor processor, IDnsSettingsProvider settings, IOptions<SkjoldOptions> options, ILogger<DnsListener> listenerLogger,
    IDnsEvents events)
    : IHostedService
{
    public DnsListener? Listener { get; private set; }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var dns = options.Value.Dns;
        if (!dns.Enabled)
            return Task.CompletedTask;

        Listener = new DnsListener(processor, new DnsListenerOptions
        {
            Address = IPAddress.Parse(dns.Address),
            Port = dns.Port,
            MaxConcurrentQueries = () => settings.Current.MaxConcurrentQueries,
            Events = events,
        }, listenerLogger);
        Listener.Start();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (Listener is not null)
            await Listener.DisposeAsync();
    }
}
