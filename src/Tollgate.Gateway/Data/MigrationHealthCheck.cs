using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Tollgate.Gateway.Data;

internal sealed class MigrationHealthCheck(MigrationState state) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(state.IsComplete
            ? HealthCheckResult.Healthy("Migrations applied.")
            : HealthCheckResult.Unhealthy("Migrations not applied yet."));
}
