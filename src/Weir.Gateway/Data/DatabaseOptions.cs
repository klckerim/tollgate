namespace Weir.Gateway.Data;

public sealed class DatabaseOptions
{
    public const string SectionName = "Database";

    /// <summary>
    /// How long to wait before the first retry of startup migrations after a failure, e.g. while a serverless database
    /// wakes up. Each further failure doubles the wait, up to <see cref="MigrationRetryMaxDelay"/>.
    /// </summary>
    public TimeSpan MigrationRetryDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The longest wait between two migration attempts.</summary>
    public TimeSpan MigrationRetryMaxDelay { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The wait after <paramref name="failures"/> failed attempts (1 or more): <see cref="MigrationRetryDelay"/>,
    /// doubled for each failure after the first, capped at <see cref="MigrationRetryMaxDelay"/>.
    /// </summary>
    public TimeSpan MigrationRetryDelayAfter(int failures)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(failures, 1);
        var delay = MigrationRetryDelay;
        for (var i = 1; i < failures && delay < MigrationRetryMaxDelay; i++)
        {
            delay *= 2;
        }

        return delay < MigrationRetryMaxDelay ? delay : MigrationRetryMaxDelay;
    }
}
