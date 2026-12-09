using System.Net;
using System.Net.Sockets;
using Skjold.Dns.Filtering;
using Skjold.Server.Data;

namespace Skjold.Server.Api;

public static class LocalRecordEndpoints
{
    public static void MapLocalRecordEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/local-records").WithTags("Local records");

        group.MapGet("/", (ConfigStore config) => config.LocalRecords.ToList())
            .WithSummary("Names that SkjoldDNS answers itself (A/AAAA, with matching reverse lookups)");

        group.MapGet("/{id:long}", (long id, ConfigStore config) =>
            config.LocalRecords.FirstOrDefault(r => r.Id == id) is { } record ? Results.Ok(record) : Results.NotFound())
            .Produces<LocalDnsRecord>().Produces(StatusCodes.Status404NotFound);

        group.MapPost("/", async (LocalRecordInput input, ConfigStore config) =>
        {
            if (!TryNormalize(input, out var record, out var error))
                return error;
            try
            {
                var created = await config.AddLocalRecordAsync(record);
                return Results.Created($"/api/local-records/{created.Id}", created);
            }
            catch (ConfigConflictException ex)
            {
                return ApiExtensions.Conflict(ex.Message);
            }
        }).GroupWrite().Produces<LocalDnsRecord>(StatusCodes.Status201Created).ProducesValidationProblem()
            .WithSummary("Add a record. Add the same name twice to give it several addresses.");

        group.MapPut("/{id:long}", async (long id, LocalRecordInput input, ConfigStore config) =>
        {
            if (!TryNormalize(input, out var record, out var error))
                return error;
            try
            {
                var updated = await config.UpdateLocalRecordAsync(id, _ => record);
                return updated is null ? Results.NotFound() : Results.Ok(updated);
            }
            catch (ConfigConflictException ex)
            {
                return ApiExtensions.Conflict(ex.Message);
            }
        }).GroupWrite().Produces<LocalDnsRecord>().ProducesValidationProblem().WithSummary("Change a record");

        group.MapDelete("/{id:long}", async (long id, ConfigStore config) =>
            await config.DeleteLocalRecordAsync(id) ? Results.NoContent() : Results.NotFound())
            .GroupWrite().WithSummary("Remove a record");
    }

    private static bool TryNormalize(LocalRecordInput input, out LocalDnsRecord record, out IResult error)
    {
        record = null!;
        error = null!;

        // Single-label names like "unifi" are allowed: that's what a home network uses.
        var name = DomainValidator.Normalize(input.Name?.Trim() ?? "");
        if (name is null)
        {
            error = ApiExtensions.ValidationError("name", "Not a valid host name");
            return false;
        }

        // IPAddress.TryParse also accepts shorthand like "10.0.0" (= 10.0.0.0); require four parts for IPv4.
        var text = input.Address?.Trim() ?? "";
        if (!IPAddress.TryParse(text, out var address)
            || address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
            || (address.AddressFamily == AddressFamily.InterNetwork && text.Count(c => c == '.') != 3))
        {
            error = ApiExtensions.ValidationError("address", "Not an IPv4 or IPv6 address");
            return false;
        }

        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            address.ScopeId = 0;

        record = new LocalDnsRecord
        {
            Name = name, Address = address.ToString(), Enabled = input.Enabled,
            Comment = string.IsNullOrWhiteSpace(input.Comment) ? null : input.Comment.Trim(),
        };
        return true;
    }
}
