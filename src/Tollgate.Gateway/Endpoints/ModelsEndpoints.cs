using System.Text.Json.Serialization;
using Tollgate.Gateway.Auth;
using Tollgate.Gateway.Routing;

namespace Tollgate.Gateway.Endpoints;

public static class ModelsEndpoints
{
    /// <summary>
    /// <c>GET /v1/models</c>: the tenant's allowed aliases that exist in configuration, in the OpenAI list shape
    /// (SPEC §5.1). Writes no request_log row.
    /// </summary>
    public static RouteGroupBuilder MapModels(this RouteGroupBuilder v1)
    {
        v1.MapGet("/models", (HttpContext context, AliasCatalog aliases) =>
        {
            var tenant = context.GetTenant();
            var models = aliases.Names
                .Where(tenant.AllowedAliases.Contains)
                .Order(StringComparer.Ordinal)
                .Select(alias => new ModelEntry(alias))
                .ToList();
            return Results.Ok(new ModelList(models));
        });

        return v1;
    }

    public sealed record ModelList(IReadOnlyList<ModelEntry> Data)
    {
        public string Object => "list";
    }

    public sealed record ModelEntry(string Id)
    {
        public string Object => "model";

        [JsonPropertyName("owned_by")]
        public string OwnedBy => "tollgate";
    }
}
