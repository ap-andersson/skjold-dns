using System.Net;
using System.Net.Http.Json;
using System.Security.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Skjold.Server.Api;
using Skjold.Server.Services;
using Skjold.Server.Sync;

namespace Skjold.Server.Tests;

public sealed class HttpsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "skjold-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void The_certificate_is_made_once_and_kept()
    {
        var first = new ServerCertificate(_dir);
        var again = new ServerCertificate(_dir);

        Assert.Equal(first.Fingerprint, again.Fingerprint);
        Assert.Matches("^([0-9A-F]{2}:){31}[0-9A-F]{2}$", first.Fingerprint);
        Assert.True(first.Certificate.HasPrivateKey);
        Assert.True(first.Certificate.NotAfter > DateTime.UtcNow.AddYears(19));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_dir, ServerCertificate.FileName)));
    }

    [Fact]
    public void Fingerprints_compare_however_they_are_written()
    {
        var fingerprint = new ServerCertificate(_dir).Fingerprint;
        Assert.Equal(fingerprint, ServerCertificate.Normalize(fingerprint.Replace(":", " ").ToLowerInvariant()));
        Assert.Null(ServerCertificate.Normalize("AB:CD"));
    }

    [Fact]
    public async Task Only_pinned_certificates_are_accepted()
    {
        var token = TestContext.Current.CancellationToken;
        var certificate = new ServerCertificate(_dir);
        var (server, address) = await StartHttpsServerAsync(certificate);
        await using var _ = server;
        var url = new Uri(address + "/hello");

        // Anyone can look at the certificate before deciding to trust it.
        Assert.Equal(certificate.Fingerprint, await CertificatePins.FetchFingerprintAsync(url, TimeSpan.FromSeconds(5), token));

        var known = new List<string?>();
        var pins = new CertificatePins(() => known);

        // Not pinned: refused, even though the server is right there.
        using (var client = new HttpClient(pins.CreateHandler()))
        {
            var refused = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetStringAsync(url, token));
            Assert.IsType<AuthenticationException>(refused.InnerException);
        }

        // Confirmed while joining.
        using (pins.Expect(certificate.Fingerprint))
        using (var client = new HttpClient(pins.CreateHandler()))
            Assert.Equal("hi", await client.GetStringAsync(url, token));

        // In the member list.
        known.Add(certificate.Fingerprint);
        using (var client = new HttpClient(pins.CreateHandler()))
            Assert.Equal("hi", await client.GetStringAsync(url, token));

        // A different certificate under a known one's address: refused.
        known.Clear();
        known.Add(new ServerCertificate(Path.Combine(_dir, "other")).Fingerprint);
        using (var client = new HttpClient(pins.CreateHandler()))
            await Assert.ThrowsAsync<HttpRequestException>(() => client.GetStringAsync(url, token));
    }

    [Fact]
    public async Task Joining_shares_both_fingerprints_and_an_https_address_needs_one()
    {
        using var primary = new SkjoldFactory("primary");
        using var replica = new SkjoldFactory("replica");
        using var admin = primary.CreateAdminClient();

        var code = (await (await admin.PostJson("/api/instances/join-codes", new JoinCodeInput(primary.Address))).Read<JoinCodeResponse>())!;
        Assert.Equal(primary.Get<ServerCertificate>().Fingerprint, code.Fingerprint);

        var missing = await replica.CreateAdminClient().PostJson("/api/join", new JoinInput("https://10.255.255.1:9443", code.Code));
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Contains("fingerprint", await missing.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        (await replica.JoinAsync(primary, replica.CreateAdminClient())).EnsureSuccessStatusCode();
        var primaryPrint = primary.Get<ServerCertificate>().Fingerprint;
        var replicaPrint = replica.Get<ServerCertificate>().Fingerprint;
        foreach (var instance in new[] { primary, replica })
        {
            var all = instance.Get<MemberStore>().All;
            Assert.Contains(all, m => m.Fingerprint == primaryPrint);
            Assert.Contains(all, m => m.Fingerprint == replicaPrint);
        }

        var self = (await replica.CreateAdminClient().GetFromJsonAsync<InstancesResponse>("/api/instances", Json.Options,
            TestContext.Current.CancellationToken))!.Self;
        Assert.Equal(replicaPrint, self.CertificateFingerprint);
    }

    private static async Task<(WebApplication App, string Address)> StartHttpsServerAsync(ServerCertificate certificate)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(certificate.Certificate)));
        var app = builder.Build();
        app.MapGet("/hello", () => "hi");
        await app.StartAsync(TestContext.Current.CancellationToken);
        return (app, app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
    }
}
