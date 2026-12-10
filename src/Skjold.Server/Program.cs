using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using Skjold.Dns.Caching;
using Skjold.Dns.Filtering;
using Skjold.Dns.Local;
using Skjold.Dns.Server;
using Skjold.Dns.Upstream;
using Skjold.Server.Api;
using Skjold.Server.Auth;
using Skjold.Server.Configuration;
using Skjold.Server.Data;
using Skjold.Server.Services;
using Skjold.Server.Sync;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<SkjoldOptions>(builder.Configuration.GetSection(SkjoldOptions.Section));
builder.Services.PostConfigure<SkjoldOptions>(o => o.DataDir = Path.GetFullPath(o.DataDir, builder.Environment.ContentRootPath));

builder.Services.ConfigureHttpJsonOptions(json =>
{
    json.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
    json.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
});
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi(OpenApiSetup.Configure);

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSkjoldAuth(sp => sp.GetRequiredService<IOptions<SkjoldOptions>>().Value.DataDir);
builder.Services.AddSingleton(sp => new Database(sp.GetRequiredService<IOptions<SkjoldOptions>>().Value.DataDir));
builder.Services.AddSingleton(sp => new AdlistFiles(sp.GetRequiredService<IOptions<SkjoldOptions>>().Value.DataDir));
builder.Services.AddSingleton<ConfigStore>();
builder.Services.AddSingleton<FilterEngine>();
builder.Services.AddSingleton<LocalRecordEngine>();
builder.Services.AddSingleton<LocalRecordService>();
builder.Services.AddSingleton(sp => new DnsCache(sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<IDnsSettingsProvider, DnsSettingsProvider>();
builder.Services.AddSingleton<IDnsEvents, DnsEventReporter>();
builder.Services.AddSingleton<UpstreamHealth>();
builder.Services.AddSingleton<IUpstreamForwarder, UpstreamForwarder>();
builder.Services.AddSingleton<QueryLogStore>();
builder.Services.AddSingleton<GroupFetch>();
builder.Services.AddSingleton<GroupStats>();
builder.Services.AddSingleton<ClientNames>();
builder.Services.AddSingleton<SyncHub>();
builder.Services.AddSingleton<MemberStore>();
builder.Services.AddSingleton<JoinCodes>();
builder.Services.AddSingleton(sp => new CertificatePins(sp.GetRequiredService<MemberStore>()));
builder.Services.AddSingleton<InstanceAddress>();
// The instance's own HTTPS certificate, for whatever HTTPS port is configured (ASPNETCORE_HTTPS_PORTS: 9443 in the image).
builder.Services.AddSingleton(sp => new ServerCertificate(
    sp.GetRequiredService<IOptions<SkjoldOptions>>().Value.DataDir, sp.GetRequiredService<ILogger<ServerCertificate>>()));
builder.Services.AddOptions<Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions>()
    .Configure<IServiceProvider>((kestrel, sp) =>
        kestrel.ConfigureHttpsDefaults(https => https.ServerCertificate = sp.GetRequiredService<ServerCertificate>().Certificate));
builder.Services.AddSingleton(sp => new QueryProcessor(
    sp.GetRequiredService<FilterEngine>(), sp.GetRequiredService<IDnsSettingsProvider>(), sp.GetRequiredService<IUpstreamForwarder>(),
    sp.GetRequiredService<IQueryLogSink>(), sp.GetService<System.Diagnostics.Metrics.IMeterFactory>(),
    sp.GetRequiredService<ILogger<QueryProcessor>>(), sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<LocalRecordEngine>(), sp.GetRequiredService<DnsCache>(), sp.GetRequiredService<IDnsEvents>()));
// Unexpected exceptions (logged by the framework) become event log errors too.
builder.Logging.Services.AddSingleton<ILoggerProvider, EventLoggerProvider>();

// First, so it stops last and records what the others say while stopping.
AddHostedSingleton<EventLog>(builder.Services);
AddHostedSingleton<FilterService>(builder.Services);
AddHostedSingleton<AdlistUpdater>(builder.Services);
AddHostedSingleton<QueryLogWriter>(builder.Services);
builder.Services.AddSingleton<IQueryLogSink>(sp => sp.GetRequiredService<QueryLogWriter>());
builder.Services.AddSingleton<QueryLogCleaner>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<QueryLogCleaner>());
AddHostedSingleton<SyncService>(builder.Services);
AddHostedSingleton<GroupKeeper>(builder.Services);
AddHostedSingleton<DnsHostedService>(builder.Services);

builder.Services.AddHttpClient(AdlistUpdater.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromMinutes(2);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("SkjoldDNS");
});
// No client timeout: the event stream stays open. Other sync requests set their own timeouts.
// HTTPS to other instances accepts only their pinned certificates.
builder.Services.AddHttpClient(SyncService.HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(sp => sp.GetRequiredService<CertificatePins>().CreateHandler());

var app = builder.Build();

// Prepare storage and the first filter before anything (including DNS) starts.
var options = app.Services.GetRequiredService<IOptions<SkjoldOptions>>().Value;
var database = app.Services.GetRequiredService<Database>();
await database.MigrateAsync();
await app.Services.GetRequiredService<ConfigStore>().InitializeAsync(
    new LocalSettings { Name = options.InstanceName ?? Environment.MachineName.ToLowerInvariant() },
    options.DefaultUpstreams is { Length: > 0 } upstreams ? new SyncedSettings { Upstreams = upstreams } : new SyncedSettings(),
    options.SeedDefaultAdlists
        ? [new Adlist { Url = "https://raw.githubusercontent.com/StevenBlack/hosts/master/hosts", Name = "StevenBlack Unified hosts" }]
        : []);
var memberStore = app.Services.GetRequiredService<MemberStore>();
await memberStore.InitializeAsync();
var auth = app.Services.GetRequiredService<AuthStore>();
await auth.InitializeAsync();
var isReplica = app.Services.GetRequiredService<ConfigStore>().Local.Role == InstanceRole.Replica;
if (options.ResetAdminPassword && isReplica)
{
    app.Logger.LogWarning("Skjold__ResetAdminPassword is ignored on a replica: the password belongs to the group. Reset it on the primary.");
}
else if (options.ResetAdminPassword)
{
    await auth.ClearPasswordAsync();
    app.Logger.LogWarning("Admin password cleared (Skjold__ResetAdminPassword). Open the web UI to set a new one, then remove the setting.");
    app.Services.GetRequiredService<EventLog>().Warning("Login",
        "The admin password was cleared (Skjold__ResetAdminPassword). Set a new one in the web UI, then remove the setting.");
}
else if (!auth.HasPassword && !string.IsNullOrEmpty(options.AdminPassword))
{
    await auth.SetPasswordAsync(options.AdminPassword);
    app.Logger.LogInformation("Admin password set from configuration");
}

// Groups from before promotion existed: the primary needs a member entry of its own.
if (!isReplica && memberStore.Members.Count > 0)
    await memberStore.EnsureSelfAsync();

if (!auth.HasPassword)
    app.Logger.LogWarning("No admin password yet. Open the web UI to set one; until then only DNS works.");

await app.Services.GetRequiredService<FilterService>().RebuildAsync();
app.Services.GetRequiredService<LocalRecordService>().Rebuild();

var eventLog = app.Services.GetRequiredService<EventLog>();
app.Lifetime.ApplicationStarted.Register(() => eventLog.Info("Instance", $"SkjoldDNS {StatusEndpoints.AppVersion} started."));
app.Lifetime.ApplicationStopping.Register(() => eventLog.Info("Instance", "SkjoldDNS is stopping."));

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.UseSkjoldRequestGuard();
app.UseGroupWrites();

app.MapOpenApi().AllowAnonymous();
app.MapAuthEndpoints();
app.MapStatusEndpoints();
app.MapSettingsEndpoints();
app.MapAdlistEndpoints();
app.MapRuleEndpoints();
app.MapLocalRecordEndpoints();
app.MapQueryEndpoints();
app.MapInstanceEndpoints();
app.MapEventEndpoints();
app.MapFallback("/api/{**path}", () => Results.NotFound());
app.MapFallbackToFile("index.html").AllowAnonymous();

app.Run();

static void AddHostedSingleton<T>(IServiceCollection services) where T : class, IHostedService
{
    services.AddSingleton<T>();
    services.AddHostedService(sp => sp.GetRequiredService<T>());
}

public partial class Program;
