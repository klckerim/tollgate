using System.Data.Common;

namespace Tollgate.Gateway.Data;

public static class DatabaseFailures
{
    /// <summary>
    /// The database is unreachable, timed out or rejected the command. EF wraps transient provider errors in an
    /// <see cref="InvalidOperationException"/> ("likely due to a transient failure") even with retries disabled.
    /// </summary>
    public static bool IsDatabaseFailure(Exception exception) =>
        exception is DbException or TimeoutException
        || exception is InvalidOperationException { InnerException: DbException or TimeoutException };
}
