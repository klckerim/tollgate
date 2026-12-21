using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Tollgate.Gateway.Data;

/// <summary>
/// Applies EF Core migrations at startup (SPEC §9), in the background so the liveness probe answers while the
/// database is still waking up. Readiness stays unhealthy until this succeeds. Safe only with a single replica.
/// </summary>
internal sealed partial class DatabaseMigrationService(
    IServiceScopeFactory scopeFactory,
    MigrationState state,
    IOptions<DatabaseOptions> options,
    TimeProvider timeProvider,
    ILogger<DatabaseMigrationService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (true)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<TollgateDbContext>();
                await db.Database.MigrateAsync(stoppingToken);
                state.MarkComplete();
                LogMigrated(logger);
                return;
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                LogMigrationFailed(logger, exception, options.Value.MigrationRetryDelay);
            }

            await Task.Delay(options.Value.MigrationRetryDelay, timeProvider, stoppingToken);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Database migrations applied")]
    private static partial void LogMigrated(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Applying database migrations failed; retrying in {RetryDelay}")]
    private static partial void LogMigrationFailed(ILogger logger, Exception exception, TimeSpan retryDelay);
}
