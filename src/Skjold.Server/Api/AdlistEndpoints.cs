using Skjold.Server.Data;
using Skjold.Server.Services;

namespace Skjold.Server.Api;

public static class AdlistEndpoints
{
    public static void MapAdlistEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/adlists").WithTags("Adlists");

        group.MapGet("/", (ConfigStore config) => config.Adlists.Select(a => ToResponse(a, config)).ToList())
            .WithSummary("Subscribed lists with their download state on this instance");

        group.MapGet("/{id:long}", (long id, ConfigStore config) =>
            config.Adlists.FirstOrDefault(a => a.Id == id) is { } adlist ? Results.Ok(ToResponse(adlist, config)) : Results.NotFound())
            .Produces<AdlistResponse>().Produces(StatusCodes.Status404NotFound);

        group.MapPost("/", async (AdlistInput input, ConfigStore config) =>
        {
            if (Validate(input) is { } error)
                return error;
            try
            {
                var adlist = await config.AddAdlistAsync(new Adlist
                {
                    Url = input.Url.Trim(), Name = Clean(input.Name), Type = input.Type, Enabled = input.Enabled,
                });
                return Results.Created($"/api/adlists/{adlist.Id}", ToResponse(adlist, config));
            }
            catch (ConfigConflictException ex)
            {
                return ApiExtensions.Conflict(ex.Message);
            }
        }).GroupWrite().Produces<AdlistResponse>(StatusCodes.Status201Created).ProducesValidationProblem().WithSummary("Subscribe to a list (hosts, plain domains or Adblock-style)");

        group.MapPut("/{id:long}", async (long id, AdlistInput input, ConfigStore config, FilterService filter) =>
        {
            if (Validate(input) is { } error)
                return error;
            try
            {
                var adlist = await config.UpdateAdlistAsync(id, a => a with
                {
                    Url = input.Url.Trim(), Name = Clean(input.Name), Type = input.Type, Enabled = input.Enabled,
                });
                await filter.RebuildAsync();
                return adlist is null ? Results.NotFound() : Results.Ok(ToResponse(adlist, config));
            }
            catch (ConfigConflictException ex)
            {
                return ApiExtensions.Conflict(ex.Message);
            }
        }).GroupWrite().Produces<AdlistResponse>().ProducesValidationProblem().WithSummary("Change a list");

        group.MapDelete("/{id:long}", async (long id, ConfigStore config, FilterService filter) =>
        {
            if (!await config.DeleteAdlistAsync(id))
                return Results.NotFound();
            await filter.RebuildAsync();
            return Results.NoContent();
        })
            .GroupWrite().WithSummary("Remove a list");

        group.MapPost("/update", async (long? id, bool? wait, AdlistUpdater updater, CancellationToken cancellationToken) =>
        {
            if (wait == true)
            {
                await updater.UpdateAsync(id, cancellationToken);
                return Results.Ok();
            }

            updater.RequestUpdate(id);
            return Results.Accepted();
        }).WithSummary("Download lists now (all, or one with ?id=). Runs locally on this instance, so it also works on replicas.");
    }

    private static AdlistResponse ToResponse(Adlist a, ConfigStore config) =>
        new(a.Id, a.Url, a.Name, a.Type, a.Enabled, a.AddedAt, config.AdlistStates.GetValueOrDefault(a.Id));

    private static IResult? Validate(AdlistInput input) =>
        ApiExtensions.IsHttpUrl(input.Url?.Trim()) ? null : ApiExtensions.ValidationError("url", "Must be an absolute http(s) URL");

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
