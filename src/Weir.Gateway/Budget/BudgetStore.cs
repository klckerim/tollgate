using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Weir.Gateway.Data;

namespace Weir.Gateway.Budget;

/// <summary>
/// Tokens held for one in-flight request. It carries the UTC <paramref name="Day"/> it was made on: settle and
/// release always use that day, never "today" (SPEC §5.4).
/// </summary>
public sealed record Reservation(Guid TenantId, DateOnly Day, long Estimate);

/// <summary>What a tenant can still reserve today, max(0, limit − used − reserved), and its daily limit.</summary>
public readonly record struct BudgetLeft(long Tokens, long DailyLimit);

/// <summary>
/// The daily token budget as explicit SQL (SPEC §5.4, ADR-0002). Each operation is one statement, so one round trip
/// and atomic by itself: reserve is a conditional upsert; settle and release update the budget and insert the usage-log
/// row in the same statement, and the row is only inserted if the budget row was updated.
/// </summary>
public sealed class BudgetStore(WeirDbContext db, TimeProvider timeProvider, IOptions<BudgetOptions> options)
{
    // The sum is compared as numeric, which can't overflow: daily_token_limit and an estimate can each be close to the
    // bigint maximum. Otherwise the statement is SPEC §5.4's, and the reasoning about its locking is the same.
    private const string ReserveSql = """
        INSERT INTO daily_usage AS u (tenant_id, day, used_tokens, reserved_tokens)
        SELECT t.id, $2, 0, $3
        FROM   tenants t
        WHERE  t.id = $1
          AND  $3 <= t.daily_token_limit
        ON CONFLICT (tenant_id, day) DO UPDATE
        SET    reserved_tokens = u.reserved_tokens + EXCLUDED.reserved_tokens
        WHERE  u.used_tokens::numeric + u.reserved_tokens + EXCLUDED.reserved_tokens
               <= (SELECT t.daily_token_limit FROM tenants t WHERE t.id = u.tenant_id)
        """;

    private const string LeftSql = """
        SELECT GREATEST(0, t.daily_token_limit::numeric - COALESCE(u.used_tokens, 0) - COALESCE(u.reserved_tokens, 0))::bigint,
               t.daily_token_limit
        FROM   tenants t
        LEFT JOIN daily_usage u ON u.tenant_id = t.id AND u.day = $2
        WHERE  t.id = $1
        """;

    // $1–$17: the usage-log row, filled in from `changed` so it exists only if the budget row was updated.
    private const string InsertLogFromChanged = """
        INSERT INTO request_log (tenant_id, alias, provider, model, status_code, error_code, prompt_tokens,
                                 completion_tokens, estimated_tokens, usage_estimated, cost_usd, latency_ms,
                                 attempts, fallback_used, created_at, trace_id, finish_reason)
        SELECT $1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17
        FROM   changed
        """;

    // used_tokens saturates instead of failing the settle: a provider can report any usage. The remaining budget feeds
    // x-weir-budget-remaining without another query.
    private const string SettleSql = $"""
        WITH changed AS (
            UPDATE daily_usage AS u
            SET    reserved_tokens = u.reserved_tokens - $19,
                   used_tokens     = u.used_tokens + LEAST($20, 9223372036854775807 - u.used_tokens)
            FROM   tenants t
            WHERE  u.tenant_id = $1 AND u.day = $18 AND t.id = u.tenant_id
            RETURNING GREATEST(0, t.daily_token_limit::numeric - u.used_tokens - u.reserved_tokens)::bigint AS remaining
        ), logged AS (
            {InsertLogFromChanged}
        )
        SELECT remaining FROM changed
        """;

    // An attempt billed at the estimate before a fallback: the request's one log row comes later (ADR-0003).
    private const string SettleWithoutLogSql = """
        UPDATE daily_usage
        SET    reserved_tokens = reserved_tokens - $3,
               used_tokens     = used_tokens + LEAST($4, 9223372036854775807 - used_tokens)
        WHERE  tenant_id = $1 AND day = $2
        """;

    private const string ReleaseSql = $"""
        WITH changed AS (
            UPDATE daily_usage
            SET    reserved_tokens = reserved_tokens - $19
            WHERE  tenant_id = $1 AND day = $18
            RETURNING 1
        ), logged AS (
            {InsertLogFromChanged}
        )
        SELECT count(*) FROM changed
        """;

    /// <summary>The budget day a new reservation counts against: today's UTC date on the gateway's clock (SPEC §5.4).</summary>
    public static DateOnly UtcToday(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        return DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
    }

    /// <summary>
    /// Reserves <paramref name="estimate"/> tokens on today's (UTC) row, creating it if needed. Null when the
    /// reservation would take the tenant over its daily limit; nothing is reserved then.
    /// </summary>
    /// <remarks>
    /// <paramref name="cancellationToken"/> (the request's) only covers getting a connection. Once the statement is
    /// sent it runs under <see cref="BudgetOptions.TimeoutSeconds"/> instead: a cancellation that arrives after
    /// PostgreSQL committed would leave tokens reserved with no <see cref="Reservation"/> to release them (ADR-0002).
    /// </remarks>
    public async Task<Reservation?> TryReserveAsync(Guid tenantId, long estimate, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(estimate);
        var day = UtcToday(timeProvider);

        var rows = await ExecuteAsync(
            Command(ReserveSql, Uuid(tenantId), Date(day), BigInt(estimate)),
            async (command, token) => await command.ExecuteNonQueryAsync(token),
            cancellationToken);

        return rows == 1 ? new Reservation(tenantId, day, estimate) : null;
    }

    /// <summary>
    /// What is left today, for the message of a refusal. A separate read, so the reserve statement stays a plain yes or
    /// no (ADR-0002); by now other requests may have settled. Null when the tenant doesn't exist.
    /// </summary>
    public async Task<BudgetLeft?> ReadLeftAsync(Guid tenantId, CancellationToken cancellationToken) =>
        await ExecuteAsync<BudgetLeft?>(
            Command(LeftSql, Uuid(tenantId), Date(UtcToday(timeProvider))),
            async (command, token) =>
            {
                await using var row = await command.ExecuteReaderAsync(token);
                return await row.ReadAsync(token) ? new BudgetLeft(row.GetInt64(0), row.GetInt64(1)) : null;
            },
            cancellationToken);

    /// <summary>
    /// Call right after <see cref="TryReserveAsync"/> succeeds: if the client is already gone
    /// (<paramref name="requestAborted"/> fired while the reserve ran), releases the reservation with
    /// <paramref name="log"/> and returns <see langword="true"/>; the request must then not go upstream (ADR-0002).
    /// Otherwise changes nothing and returns <see langword="false"/>.
    /// </summary>
    public async Task<bool> ReleaseIfAbortedAsync(Reservation reservation, RequestLog log, CancellationToken requestAborted)
    {
        if (!requestAborted.IsCancellationRequested)
        {
            return false;
        }

        await ReleaseAsync(reservation, log);
        return true;
    }

    /// <summary>
    /// Moves the reservation to <paramref name="actualTokens"/> used and writes <paramref name="log"/>, atomically.
    /// Returns the tokens left for the reservation's day, max(0, limit − used − reserved).
    /// </summary>
    /// <remarks>
    /// Not cancellable by the request; bounded by <see cref="BudgetOptions.TimeoutSeconds"/>. The provider has done the
    /// work, so a client that disconnected must not stop it from being counted (SPEC §5.4).
    /// </remarks>
    /// <exception cref="InvalidOperationException">No budget row for the reservation; nothing was written.</exception>
    public async Task<long> SettleAsync(Reservation reservation, long actualTokens, RequestLog log)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(actualTokens);
        var command = LoggedCommand(SettleSql, reservation, log, BigInt(actualTokens));

        var remaining = await ExecuteAsync(
            command, async (run, token) => await run.ExecuteScalarAsync(token), CancellationToken.None);

        return remaining is long left ? left : throw MissingRow(reservation, "settle");
    }

    /// <summary>
    /// Moves the reservation to <paramref name="actualTokens"/> used without a usage-log row: for an attempt billed at
    /// the estimate before a fallback, whose request writes its one row later (ADR-0003). Not cancellable by the
    /// request, like <see cref="SettleAsync"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">No budget row for the reservation; nothing was written.</exception>
    public async Task SettleWithoutLogAsync(Reservation reservation, long actualTokens)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        ArgumentOutOfRangeException.ThrowIfNegative(actualTokens);
        var command = Command(
            SettleWithoutLogSql,
            Uuid(reservation.TenantId), Date(reservation.Day), BigInt(reservation.Estimate), BigInt(actualTokens));

        var rows = await ExecuteAsync(
            command, async (run, token) => await run.ExecuteNonQueryAsync(token), CancellationToken.None);

        if (rows != 1)
        {
            throw MissingRow(reservation, "settle");
        }
    }

    /// <summary>Returns the reservation unused and writes <paramref name="log"/>, atomically.</summary>
    /// <remarks>Like <see cref="SettleAsync"/>, not cancellable by the request.</remarks>
    /// <exception cref="InvalidOperationException">No budget row for the reservation; nothing was written.</exception>
    public async Task ReleaseAsync(Reservation reservation, RequestLog log)
    {
        var command = LoggedCommand(ReleaseSql, reservation, log);

        var rows = await ExecuteAsync(
            command, async (run, token) => await run.ExecuteScalarAsync(token), CancellationToken.None);

        if (rows is not 1L)
        {
            throw MissingRow(reservation, "release");
        }
    }

    /// <summary>
    /// Opens the context's connection (cancellable by <paramref name="connectToken"/>), then runs the command under
    /// the store's own timeout only.
    /// </summary>
    private async Task<T> ExecuteAsync<T>(
        NpgsqlCommand command, Func<NpgsqlCommand, CancellationToken, Task<T>> run, CancellationToken connectToken)
    {
        await using (command)
        {
            await db.Database.OpenConnectionAsync(connectToken);
            try
            {
                command.Connection = (NpgsqlConnection)db.Database.GetDbConnection();
                using var timeout = new CancellationTokenSource(options.Value.Timeout);
                return await run(command, timeout.Token);
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        }
    }

    /// <summary>$1–$17 the log row, $18 day, $19 estimate, then <paramref name="extra"/> from $20.</summary>
    private NpgsqlCommand LoggedCommand(string sql, Reservation reservation, RequestLog log, params NpgsqlParameter[] extra)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        ArgumentNullException.ThrowIfNull(log);
        if (log.TenantId != reservation.TenantId)
        {
            throw new ArgumentException("The log row belongs to a different tenant than the reservation.", nameof(log));
        }

        return Command(
            sql,
            [
                Uuid(reservation.TenantId),
                Text(log.Alias),
                Text(log.Provider),
                Text(log.Model),
                Int(log.StatusCode),
                Text(log.ErrorCode),
                BigInt(log.PromptTokens),
                BigInt(log.CompletionTokens),
                BigInt(log.EstimatedTokens),
                new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Boolean, Value = log.UsageEstimated },
                new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Numeric, Value = (object?)log.CostUsd ?? DBNull.Value },
                Int(log.LatencyMs),
                Int(log.Attempts),
                new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Boolean, Value = log.FallbackUsed },
                new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = timeProvider.GetUtcNow() },
                Text(log.TraceId),
                Text(log.FinishReason),
                Date(reservation.Day),
                BigInt(reservation.Estimate),
                .. extra,
            ]);
    }

    private static InvalidOperationException MissingRow(Reservation reservation, string operation) => new(
        $"No budget row for tenant {reservation.TenantId} on {reservation.Day:yyyy-MM-dd} to {operation}; nothing was written.");

    private static NpgsqlCommand Command(string sql, params NpgsqlParameter[] parameters)
    {
        var command = new NpgsqlCommand(sql) { CommandType = CommandType.Text };
        command.Parameters.AddRange(parameters);
        return command;
    }

    private static NpgsqlParameter Uuid(Guid value) => new() { NpgsqlDbType = NpgsqlDbType.Uuid, Value = value };

    private static NpgsqlParameter Date(DateOnly value) => new() { NpgsqlDbType = NpgsqlDbType.Date, Value = value };

    private static NpgsqlParameter BigInt(long? value) =>
        new() { NpgsqlDbType = NpgsqlDbType.Bigint, Value = (object?)value ?? DBNull.Value };

    private static NpgsqlParameter Int(int value) => new() { NpgsqlDbType = NpgsqlDbType.Integer, Value = value };

    private static NpgsqlParameter Text(string? value) =>
        new() { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)value ?? DBNull.Value };
}
