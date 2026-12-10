using Skjold.Dns.Upstream;
using Skjold.Server.Data;

namespace Skjold.Server.Api;

public static class SettingsEndpoints
{
    public static void MapSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/settings").WithTags("Settings");

        group.MapGet("/", (ConfigStore config) => config.Settings).WithSummary("DNS and blocking settings (shared by all instances)");

        group.MapPut("/", async (SyncedSettings settings, ConfigStore config) =>
        {
            var errors = new Dictionary<string, string[]>();
            var upstreams = settings.Upstreams.Select(u => u.Trim()).Where(u => u.Length > 0).ToArray();
            if (upstreams.Length == 0)
                errors["upstreams"] = ["At least one upstream is required"];
            var invalid = upstreams.Where(u => !UpstreamServer.TryParse(u, out _)).ToArray();
            if (invalid.Length > 0)
                errors["upstreams"] = [$"Not an IP address or IP:port: {string.Join(", ", invalid)}"];
            if (settings.UpstreamTimeoutMs is < 100 or > 30_000)
                errors["upstreamTimeoutMs"] = ["Must be between 100 and 30000"];
            if (settings.BlockedTtl is < 0 or > 86_400)
                errors["blockedTtl"] = ["Must be between 0 and 86400"];
            if (settings.AdlistUpdateIntervalHours is < 1 or > 24 * 30)
                errors["adlistUpdateIntervalHours"] = ["Must be between 1 and 720"];
            if (settings.CacheSize is < 0 or > 1_000_000)
                errors["cacheSize"] = ["Must be between 0 and 1000000"];
            if (settings.CacheMaxTtl is < 1 or > 7 * 86_400)
                errors["cacheMaxTtl"] = ["Must be between 1 and 604800"];
            if (settings.CacheMinTtl < 0 || settings.CacheMinTtl > Math.Min(3_600, settings.CacheMaxTtl))
                errors["cacheMinTtl"] = ["Must be between 0 and 3600, and not above the maximum"];
            if (settings.RateLimitPerSecond is < 0 or > 100_000)
                errors["rateLimitPerSecond"] = ["Must be between 0 (no limit) and 100000"];
            if (errors.Count > 0)
                return Results.ValidationProblem(errors);

            await config.UpdateSettingsAsync(settings with { Upstreams = upstreams });
            return Results.Ok(config.Settings);
        }).GroupWrite().Produces<SyncedSettings>().ProducesValidationProblem().WithSummary("Replace the settings");
    }
}
