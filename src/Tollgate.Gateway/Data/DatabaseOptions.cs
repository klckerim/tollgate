namespace Tollgate.Gateway.Data;

public sealed class DatabaseOptions
{
    public const string SectionName = "Database";

    /// <summary>
    /// How long to wait before retrying startup migrations after a failure, e.g. while a serverless database wakes up.
    /// </summary>
    public TimeSpan MigrationRetryDelay { get; set; } = TimeSpan.FromSeconds(5);
}
