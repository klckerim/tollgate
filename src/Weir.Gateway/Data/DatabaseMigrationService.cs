using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Weir.Gateway.Data;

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
        var failures = 0;
        while (true)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<WeirDbContext>();
                await db.Database.MigrateAsync(stoppingToken);
                state.MarkComplete();
                LogMigrated(logger, failures + 1);
                return;
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                failures++;
                var delay = options.Value.MigrationRetryDelayAfter(failures);
                // A database that is still waking up fails the same way every time: the stack once, then one line each.
                if (failures == 1)
                {
                    LogMigrationFailed(logger, exception, delay);
                }
                else
                {
                    LogMigrationStillFailing(logger, failures, exception.GetType().Name, exception.Message, delay);
                }

                await Task.Delay(delay, timeProvider, stoppingToken);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Database migrations applied (attempt {Attempt})")]
    private static partial void LogMigrated(ILogger logger, int attempt);

    [LoggerMessage(Level = LogLevel.Error, Message = "Applying database migrations failed; retrying in {RetryDelay}")]
    private static partial void LogMigrationFailed(ILogger logger, Exception exception, TimeSpan retryDelay);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Applying database migrations failed again (attempt {Attempt}, {ErrorType}: {ErrorMessage}); retrying in {RetryDelay}")]
    private static partial void LogMigrationStillFailing(
        ILogger logger, int attempt, string errorType, string errorMessage, TimeSpan retryDelay);
}
