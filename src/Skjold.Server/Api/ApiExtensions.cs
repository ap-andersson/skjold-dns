using Microsoft.AspNetCore.OpenApi;
using Skjold.Server.Data;

namespace Skjold.Server.Api;

public static class ApiExtensions
{
    /// <summary>
    /// A change to the group's config: made on the primary and pushed to every instance. On a replica the
    /// request is relayed to the primary (see <see cref="Sync.GroupWrites"/>).
    /// </summary>
    public static RouteHandlerBuilder GroupWrite(this RouteHandlerBuilder builder) =>
        builder.WithMetadata(new Sync.GroupWriteMetadata()).ProducesProblem(StatusCodes.Status503ServiceUnavailable);

    /// <summary>
    /// Documents an optional JSON body without declaring one to routing: a declared body makes requests without a
    /// Content-Type miss the endpoint. The handler reads it itself.
    /// </summary>
    public static RouteHandlerBuilder OptionalJsonBody<T>(this RouteHandlerBuilder builder) =>
        builder.AddOpenApiOperationTransformer(async (operation, context, cancellationToken) =>
        {
            var schema = await context.GetOrCreateSchemaAsync(typeof(T), null, cancellationToken);
            operation.RequestBody = new Microsoft.OpenApi.OpenApiRequestBody
            {
                Required = false,
                Content = new Dictionary<string, Microsoft.OpenApi.OpenApiMediaType> { ["application/json"] = new() { Schema = schema } },
            };
        });

    public static IResult ValidationError(string field, string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });

    public static IResult Conflict(string message) =>
        Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Conflict", detail: message);

    public static (DateTimeOffset From, DateTimeOffset To) Window(TimeProvider time, int? hours)
    {
        var to = time.GetUtcNow();
        return (to.AddHours(-Math.Clamp(hours ?? 24, 1, 24 * 90)), to);
    }

    public static bool IsHttpUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
