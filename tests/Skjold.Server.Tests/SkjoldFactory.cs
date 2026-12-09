using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Skjold.Server.Auth;
using Skjold.Server.Services;
using Skjold.Server.Sync;

namespace Skjold.Server.Tests;

/// <summary>
/// A full SkjoldDNS instance in-process: own temp data dir, DNS on a random localhost port,
/// adlist downloads served by <see cref="Lists"/>, and requests to other instances routed in-process by host.
/// </summary>
public sealed class SkjoldFactory : WebApplicationFactory<Program>
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "skjold-tests", Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string?> _settings;

    public const string AdminPassword = "test-password-1";

    /// <summary>All instances of all tests, by host, so instances can reach each other in-process.</summary>
    private static readonly ConcurrentDictionary<string, SkjoldFactory> Network = new();

    public SkjoldFactory(string name = "test", bool presetPassword = true)
    {
        Address = $"http://{name}-{Guid.NewGuid().ToString("N")[..8]}.test";
        Network[new Uri(Address).Host] = this;
        _settings = new()
        {
            ["Skjold:DataDir"] = _dataDir,
            ["Skjold:InstanceName"] = name,
            ["Skjold:Dns:Address"] = "127.0.0.1",
            ["Skjold:Dns:Port"] = "0",
            ["Skjold:SeedDefaultAdlists"] = "false",
            ["Skjold:AutoUpdateAdlists"] = "false",
            ["Skjold:AdminPassword"] = presetPassword ? AdminPassword : null,
        };
    }

    public FakeListServer Lists { get; } = new();

    /// <summary>How the other instances reach this one (and what it reports as its own address when joining).</summary>
    public string Address { get; }

    /// <summary>Simulates the machine being unreachable: requests to it fail to connect.</summary>
    public bool Down { get; set; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        foreach (var (key, value) in _settings)
            if (value is not null)
                builder.UseSetting(key, value);

        builder.ConfigureServices(services =>
        {
            services.AddHttpClient(AdlistUpdater.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => Lists);
            // Requests between instances are routed by host to the right in-process server.
            services.AddHttpClient(SyncService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new NetworkRouter());
        });
    }

    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();

    /// <summary>Every test client sends the header the UI sends; tests that check the guard remove it.</summary>
    protected override void ConfigureClient(HttpClient client)
    {
        base.ConfigureClient(client);
        client.DefaultRequestHeaders.Add(AuthSetup.CsrfHeader, "1");
    }

    /// <summary>A client with a logged-in admin session (cookie).</summary>
    public HttpClient CreateAdminClient()
    {
        var client = CreateClient();
        using var response = client.PostAsync("/api/auth/login",
            System.Net.Http.Json.JsonContent.Create(new { password = AdminPassword })).GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();
        return client;
    }

    /// <summary>Creates an API key directly in the store and returns its secret.</summary>
    public string CreateApiKey(ApiKeyAccess access = ApiKeyAccess.Full) =>
        Get<AuthStore>().CreateKeyAsync("test", access).GetAwaiter().GetResult().Secret;

    /// <summary>Makes a join code on <paramref name="primary"/> and joins it from a fresh client of this instance.</summary>
    public async Task<HttpResponseMessage> JoinAsync(SkjoldFactory primary, HttpClient? client = null, string? code = null)
    {
        if (code is null)
        {
            using var admin = primary.CreateAdminClient();
            code = (await (await admin.PostJson("/api/instances/join-codes", new Api.JoinCodeInput(primary.Address))).Read<Api.JoinCodeResponse>())!.Code;
        }

        return await (client ?? CreateClient()).PostJson("/api/join",
            new Api.JoinInput(primary.Address.Replace("http://", ""), code, null, Address));
    }

    public IPEndPoint DnsEndPoint => Get<DnsHostedService>().Listener!.UdpEndPoint!;

    private bool _disposed;

    protected override void Dispose(bool disposing)
    {
        _disposed = true;
        Network.TryRemove(new Uri(Address).Host, out _);
        base.Dispose(disposing);
        try
        {
            Directory.Delete(_dataDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class NetworkRouter : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!Network.TryGetValue(request.RequestUri!.Host, out var target) || target.Down || target._disposed)
                throw new HttpRequestException("Connection refused");
            // Not disposed here: an event stream keeps reading the response after this returns.
            var invoker = new HttpMessageInvoker(target.Server.CreateHandler(), disposeHandler: false);
            return await invoker.SendAsync(request, cancellationToken);
        }
    }

    public sealed class FakeListServer : HttpMessageHandler
    {
        public ConcurrentDictionary<string, string> Content { get; } = new();
        public int Requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            if (!Content.TryGetValue(request.RequestUri!.ToString(), out var body))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            var etag = $"\"{body.GetHashCode():x}\"";
            if (request.Headers.IfNoneMatch.Any(t => t.Tag == etag))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));

            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
            response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue(etag);
            return Task.FromResult(response);
        }
    }
}
