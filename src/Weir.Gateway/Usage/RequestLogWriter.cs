using Microsoft.Extensions.Options;
using Weir.Gateway.Budget;
using Weir.Gateway.Data;

namespace Weir.Gateway.Usage;

/// <summary>
/// The plain usage-log insert for requests rejected before a reservation was made (SPEC §5.6). Requests with a
/// reservation are logged by <see cref="BudgetStore"/>, in the same statement as their settle or release.
/// </summary>
public sealed partial class RequestLogWriter(
    WeirDbContext db, TimeProvider timeProvider, IOptions<BudgetOptions> options, ILogger<RequestLogWriter> logger)
{
    /// <summary>
    /// Inserts <paramref name="log"/>. Never throws: a failed insert is logged and the response stays as it is. Not
    /// cancellable by the request; bounded by <see cref="BudgetOptions.TimeoutSeconds"/>.
    /// </summary>
    public async Task WriteAsync(RequestLog log)
    {
        ArgumentNullException.ThrowIfNull(log);
        log.CreatedAt = timeProvider.GetUtcNow();
        db.RequestLog.Add(log);
        try
        {
            using var timeout = new CancellationTokenSource(options.Value.Timeout);
            await db.SaveChangesAsync(timeout.Token);
        }
        catch (Exception exception) // SPEC §5.6: whatever went wrong, the client still gets its answer.
        {
            LogInsertFailed(logger, exception, log.StatusCode);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not write the usage-log row of a {StatusCode} response")]
    private static partial void LogInsertFailed(ILogger logger, Exception exception, int statusCode);
}
