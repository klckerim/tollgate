using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Tollgate.ServiceDefaults;

namespace Tollgate.Gateway.Endpoints;

public static class HealthEndpoints
{
    /// <summary>
    /// Maps the health endpoints in every environment: Container Apps uses them as probes (SPEC §5.1).
    /// </summary>
    public static IEndpointRouteBuilder MapHealthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapHealthChecks("/health/live", new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains(HealthCheckTags.Live),
        }).AllowAnonymous();

        // Readiness runs every check: the database is reachable and migrations are applied.
        app.MapHealthChecks("/health/ready").AllowAnonymous();

        return app;
    }
}
