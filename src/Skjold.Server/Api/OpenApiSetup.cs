using Microsoft.AspNetCore.OpenApi;

namespace Skjold.Server.Api;

public static class OpenApiSetup
{
    /// <summary>
    /// The API always writes every property, so mark them all as required. That gives clients
    /// (like the generated TypeScript types) non-optional fields instead of "maybe undefined" everywhere.
    /// </summary>
    public static void Configure(OpenApiOptions options)
    {
        // Describe API keys so generated clients and API browsers know how to authenticate.
        options.AddDocumentTransformer((document, _, _) =>
        {
            document.Components ??= new Microsoft.OpenApi.OpenApiComponents();
            document.Components.SecuritySchemes ??= new Dictionary<string, Microsoft.OpenApi.IOpenApiSecurityScheme>();
            document.Components.SecuritySchemes["apiKey"] = new Microsoft.OpenApi.OpenApiSecurityScheme
            {
                Type = Microsoft.OpenApi.SecuritySchemeType.Http,
                Scheme = "bearer",
                Description = "An API key from Settings (skj_…). The web UI uses a session cookie instead.",
            };
            document.Security ??= [];
            document.Security.Add(new Microsoft.OpenApi.OpenApiSecurityRequirement
            {
                [new Microsoft.OpenApi.OpenApiSecuritySchemeReference("apiKey", document)] = [],
            });
            return Task.CompletedTask;
        });

        options.AddSchemaTransformer((schema, _, _) =>
        {
            if (schema.Properties is { Count: > 0 } properties)
            {
                schema.Required ??= new HashSet<string>();
                foreach (var name in properties.Keys)
                    schema.Required.Add(name);
            }

            return Task.CompletedTask;
        });
    }
}
