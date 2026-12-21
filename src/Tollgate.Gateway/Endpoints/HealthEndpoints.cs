using Microsoft.AspNetCore.Diagnostics.HealthChecks;

namespace Tollgate.Gateway.Endpoints;

public static class HealthEndpoints
{
    public const string LiveTag = "live";

    /// <summary>
    /// Maps the health endpoints in every environment: Container Apps uses them as probes (SPEC §5.1).
    /// </summary>
    public static IEndpointRouteBuilder MapHealthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapHealthChecks("/health/live", new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains(LiveTag),
        });

        return app;
    }
}
