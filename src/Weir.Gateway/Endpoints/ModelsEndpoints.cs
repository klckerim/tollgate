using System.Text.Json.Serialization;
using Weir.Gateway.Auth;
using Weir.Gateway.Routing;

namespace Weir.Gateway.Endpoints;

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

        /// <summary>
        /// OpenAI's Model object carries its creation time in Unix seconds, and strict clients expect it. An alias has
        /// no creation date, so it is a fixed 0 ("unknown"), the same on every restart (SPEC §5.1).
        /// </summary>
        public long Created => 0;

        [JsonPropertyName("owned_by")]
        public string OwnedBy => "weir";
    }
}
