using Skjold.Dns.Filtering;
using Skjold.Server.Data;
using Skjold.Server.Services;

namespace Skjold.Server.Api;

public static class RuleEndpoints
{
    public static void MapRuleEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/rules").WithTags("Rules");

        group.MapGet("/", (ListType? type, ConfigStore config) =>
            config.Rules.Where(r => type is null || r.Type == type).ToList())
            .WithSummary("Your own allow and block rules");

        group.MapGet("/{id:long}", (long id, ConfigStore config) =>
            config.Rules.FirstOrDefault(r => r.Id == id) is { } rule ? Results.Ok(rule) : Results.NotFound())
            .Produces<Rule>().Produces(StatusCodes.Status404NotFound);

        group.MapPost("/", async (RuleInput input, ConfigStore config, FilterService filter) =>
        {
            if (!TryNormalize(input, out var rule, out var error))
                return error;
            try
            {
                var created = await config.AddRuleAsync(rule);
                await filter.RebuildAsync();
                return Results.Created($"/api/rules/{created.Id}", created);
            }
            catch (ConfigConflictException ex)
            {
                return ApiExtensions.Conflict(ex.Message);
            }
        }).GroupWrite().Produces<Rule>(StatusCodes.Status201Created).ProducesValidationProblem().WithSummary("Add a rule. \"*.example.com\" as an exact rule becomes a wildcard rule.");

        group.MapPut("/{id:long}", async (long id, RuleInput input, ConfigStore config, FilterService filter) =>
        {
            if (!TryNormalize(input, out var rule, out var error))
                return error;
            try
            {
                var updated = await config.UpdateRuleAsync(id, _ => rule);
                await filter.RebuildAsync();
                return updated is null ? Results.NotFound() : Results.Ok(updated);
            }
            catch (ConfigConflictException ex)
            {
                return ApiExtensions.Conflict(ex.Message);
            }
        }).GroupWrite().Produces<Rule>().ProducesValidationProblem().WithSummary("Change a rule");

        group.MapDelete("/{id:long}", async (long id, ConfigStore config, FilterService filter) =>
        {
            if (!await config.DeleteRuleAsync(id))
                return Results.NotFound();
            await filter.RebuildAsync();
            return Results.NoContent();
        })
            .GroupWrite().WithSummary("Remove a rule");
    }

    private static bool TryNormalize(RuleInput input, out Rule rule, out IResult error)
    {
        rule = null!;
        error = null!;
        var value = input.Value?.Trim() ?? "";
        var match = input.Match;

        if (match == RuleMatch.Regex)
        {
            var regexError = value.Length == 0 ? "empty pattern" : FilterSnapshot.ValidateRegex(value);
            if (regexError is not null)
            {
                error = ApiExtensions.ValidationError("value", $"Invalid regular expression: {regexError}");
                return false;
            }
        }
        else
        {
            if (value.StartsWith("*."))
            {
                match = RuleMatch.Wildcard;
                value = value[2..];
            }

            var normalized = DomainValidator.Normalize(value);
            if (normalized is null)
            {
                error = ApiExtensions.ValidationError("value", "Not a valid domain");
                return false;
            }

            value = normalized;
        }

        rule = new Rule
        {
            Type = input.Type, Match = match, Value = value, Enabled = input.Enabled,
            Comment = string.IsNullOrWhiteSpace(input.Comment) ? null : input.Comment.Trim(),
        };
        return true;
    }
}
