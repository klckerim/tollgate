using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Weir.Gateway.Budget;
using Weir.Gateway.Data;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>Reserve, settle and release against real PostgreSQL (SPEC §5.4). Concurrency is in step 5.6.</summary>
public sealed class BudgetStoreTests(PostgresFixture postgres)
{
    private const long Limit = 1_000;

    private static readonly DateTimeOffset LateEvening = new(2026, 12, 21, 23, 59, 59, TimeSpan.Zero);
    private static readonly DateOnly Today = new(2026, 12, 21);

    private readonly FakeTimeProvider _clock = new(LateEvening);

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task First_reservation_of_the_day_creates_the_row()
    {
        var (store, tenant, db) = await SetUpAsync();

        var reservation = await store.TryReserveAsync(tenant, 300, CancellationToken);

        Assert.Equal(new Reservation(tenant, Today, 300), reservation);
        Assert.Equal((0, 300), await UsageAsync(db, tenant, Today));
    }

    [Fact]
    public async Task Reservations_add_up_on_the_same_row()
    {
        var (store, tenant, db) = await SetUpAsync();

        await store.TryReserveAsync(tenant, 300, CancellationToken);
        await store.TryReserveAsync(tenant, 200, CancellationToken);

        Assert.Equal((0, 500), await UsageAsync(db, tenant, Today));
    }

    [Fact]
    public async Task Reservation_up_to_exactly_the_limit_succeeds()
    {
        var (store, tenant, db) = await SetUpAsync();

        Assert.NotNull(await store.TryReserveAsync(tenant, 600, CancellationToken));
        Assert.NotNull(await store.TryReserveAsync(tenant, 400, CancellationToken));

        Assert.Equal((0, Limit), await UsageAsync(db, tenant, Today));
    }

    [Fact]
    public async Task Reservation_over_the_limit_is_refused_and_changes_nothing()
    {
        var (store, tenant, db) = await SetUpAsync();
        await store.TryReserveAsync(tenant, 600, CancellationToken);

        Assert.Null(await store.TryReserveAsync(tenant, 401, CancellationToken));

        Assert.Equal((0, 600), await UsageAsync(db, tenant, Today));
    }

    [Fact]
    public async Task First_reservation_over_the_limit_creates_no_row()
    {
        var (store, tenant, db) = await SetUpAsync();

        Assert.Null(await store.TryReserveAsync(tenant, Limit + 1, CancellationToken));

        Assert.Null(await FindUsageAsync(db, tenant, Today));
    }

    [Fact]
    public async Task Used_tokens_count_against_the_limit()
    {
        var (store, tenant, db) = await SetUpAsync();
        var first = await store.TryReserveAsync(tenant, 500, CancellationToken);
        await store.SettleAsync(first!, 900, Log(tenant));

        Assert.Null(await store.TryReserveAsync(tenant, 101, CancellationToken));
        Assert.NotNull(await store.TryReserveAsync(tenant, 100, CancellationToken));
        Assert.Equal((900, 100), await UsageAsync(db, tenant, Today));
    }

    [Fact]
    public async Task Unknown_tenant_gets_no_reservation()
    {
        var (store, _, _) = await SetUpAsync();

        Assert.Null(await store.TryReserveAsync(Guid.NewGuid(), 1, CancellationToken));
    }

    [Fact]
    public async Task Settle_replaces_the_estimate_with_actual_usage_and_writes_the_log_row()
    {
        var (store, tenant, db) = await SetUpAsync();
        var reservation = await store.TryReserveAsync(tenant, 300, CancellationToken);
        _clock.Advance(TimeSpan.FromMilliseconds(500));

        var remaining = await store.SettleAsync(reservation!, 250, Log(tenant, promptTokens: 100, completionTokens: 150));

        Assert.Equal(Limit - 250, remaining);
        Assert.Equal((250, 0), await UsageAsync(db, tenant, Today));
        var row = Assert.Single(await db.RequestLog.AsNoTracking().ToListAsync(CancellationToken));
        Assert.Equal(tenant, row.TenantId);
        Assert.Equal("fast", row.Alias);
        Assert.Equal("primary", row.Provider);
        Assert.Equal("model-a", row.Model);
        Assert.Equal(200, row.StatusCode);
        Assert.Null(row.ErrorCode);
        Assert.Equal(100, row.PromptTokens);
        Assert.Equal(150, row.CompletionTokens);
        Assert.Equal(300, row.EstimatedTokens);
        Assert.Equal(0.000123m, row.CostUsd);
        Assert.Equal(42, row.LatencyMs);
        Assert.Equal(1, row.Attempts);
        Assert.False(row.FallbackUsed);
        Assert.False(row.UsageEstimated);
        Assert.Equal(LateEvening.AddMilliseconds(500), row.CreatedAt);
    }

    [Fact]
    public async Task Remaining_counts_other_reservations_and_never_goes_below_zero()
    {
        var (store, tenant, _) = await SetUpAsync();
        var first = await store.TryReserveAsync(tenant, 400, CancellationToken);
        await store.TryReserveAsync(tenant, 300, CancellationToken);

        Assert.Equal(Limit - 100 - 300, await store.SettleAsync(first!, 100, Log(tenant)));

        var third = await store.TryReserveAsync(tenant, 100, CancellationToken);
        // Actual usage can exceed the estimate and the limit (SPEC §12).
        Assert.Equal(0, await store.SettleAsync(third!, 5_000, Log(tenant)));
    }

    [Fact]
    public async Task Settle_and_release_use_the_reservations_day_not_today()
    {
        var (store, tenant, db) = await SetUpAsync();
        var settled = await store.TryReserveAsync(tenant, 300, CancellationToken);
        var released = await store.TryReserveAsync(tenant, 200, CancellationToken);

        _clock.Advance(TimeSpan.FromSeconds(2)); // 00:00:01 the next day
        await store.SettleAsync(settled!, 250, Log(tenant));
        await store.ReleaseAsync(released!, Log(tenant, statusCode: 502, errorCode: "upstream_unavailable"));

        Assert.Equal((250, 0), await UsageAsync(db, tenant, Today));
        Assert.Null(await FindUsageAsync(db, tenant, Today.AddDays(1)));
    }

    [Fact]
    public async Task A_new_day_starts_with_a_fresh_budget()
    {
        var (store, tenant, db) = await SetUpAsync();
        await store.TryReserveAsync(tenant, Limit, CancellationToken);

        _clock.Advance(TimeSpan.FromSeconds(2));
        var reservation = await store.TryReserveAsync(tenant, Limit, CancellationToken);

        Assert.Equal(Today.AddDays(1), reservation!.Day);
        Assert.Equal((0, Limit), await UsageAsync(db, tenant, Today.AddDays(1)));
    }

    [Fact]
    public async Task Release_returns_the_reservation_and_writes_the_log_row()
    {
        var (store, tenant, db) = await SetUpAsync();
        var reservation = await store.TryReserveAsync(tenant, 300, CancellationToken);

        await store.ReleaseAsync(reservation!, Log(tenant, statusCode: 400, errorCode: null, provider: "primary"));

        Assert.Equal((0, 0), await UsageAsync(db, tenant, Today));
        var row = Assert.Single(await db.RequestLog.AsNoTracking().ToListAsync(CancellationToken));
        Assert.Equal(400, row.StatusCode);
        Assert.Equal(300, row.EstimatedTokens);
    }

    [Fact]
    public async Task Settle_is_atomic_with_its_log_row()
    {
        var (store, tenant, db) = await SetUpAsync();
        var reservation = await store.TryReserveAsync(tenant, 300, CancellationToken);
        // PostgreSQL rejects NUL in text, so the log insert fails after the budget update ran.
        var badLog = Log(tenant, errorCode: "bad\0code");

        await Assert.ThrowsAsync<PostgresException>(() => store.SettleAsync(reservation!, 250, badLog));

        Assert.Equal((0, 300), await UsageAsync(db, tenant, Today));
        Assert.Empty(await db.RequestLog.AsNoTracking().ToListAsync(CancellationToken));
    }

    [Fact]
    public async Task Release_is_atomic_with_its_log_row()
    {
        var (store, tenant, db) = await SetUpAsync();
        var reservation = await store.TryReserveAsync(tenant, 300, CancellationToken);

        await Assert.ThrowsAsync<PostgresException>(
            () => store.ReleaseAsync(reservation!, Log(tenant, errorCode: "bad\0code")));

        Assert.Equal((0, 300), await UsageAsync(db, tenant, Today));
        Assert.Empty(await db.RequestLog.AsNoTracking().ToListAsync(CancellationToken));
    }

    [Fact]
    public async Task Settle_without_log_moves_the_reservation_to_used_on_its_own_day_and_writes_no_row()
    {
        var (store, tenant, db) = await SetUpAsync();
        var reservation = await store.TryReserveAsync(tenant, 300, CancellationToken);

        _clock.Advance(TimeSpan.FromSeconds(2)); // the next day: still the reservation's day
        await store.SettleWithoutLogAsync(reservation!, 300);

        Assert.Equal((300, 0), await UsageAsync(db, tenant, Today));
        Assert.Null(await FindUsageAsync(db, tenant, Today.AddDays(1)));
        Assert.Empty(await db.RequestLog.AsNoTracking().ToListAsync(CancellationToken));
    }

    [Fact]
    public async Task Settle_without_log_saturates_used_tokens()
    {
        var (store, tenant, db) = await SetUpAsync();
        var reservation = await store.TryReserveAsync(tenant, 300, CancellationToken);

        await store.SettleWithoutLogAsync(reservation!, long.MaxValue);

        Assert.Equal((long.MaxValue, 0), await UsageAsync(db, tenant, Today));
    }

    [Fact]
    public async Task Settle_without_log_with_no_budget_row_throws_and_writes_nothing()
    {
        var (store, tenant, db) = await SetUpAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.SettleWithoutLogAsync(new Reservation(tenant, Today, 300), 300));

        Assert.Null(await FindUsageAsync(db, tenant, Today));
    }

    [Fact]
    public async Task Settle_without_log_of_more_than_is_reserved_fails_and_changes_nothing()
    {
        var (store, tenant, db) = await SetUpAsync();
        await store.TryReserveAsync(tenant, 300, CancellationToken);

        await Assert.ThrowsAsync<PostgresException>(
            () => store.SettleWithoutLogAsync(new Reservation(tenant, Today, 301), 300));

        Assert.Equal((0, 300), await UsageAsync(db, tenant, Today));
    }

    [Fact]
    public async Task Settling_more_than_is_reserved_fails_and_writes_nothing()
    {
        var (store, tenant, db) = await SetUpAsync();
        await store.TryReserveAsync(tenant, 300, CancellationToken);

        await Assert.ThrowsAsync<PostgresException>(
            () => store.SettleAsync(new Reservation(tenant, Today, 301), 250, Log(tenant)));

        Assert.Equal((0, 300), await UsageAsync(db, tenant, Today));
        Assert.Empty(await db.RequestLog.AsNoTracking().ToListAsync(CancellationToken));
    }

    [Fact]
    public async Task Log_row_of_another_tenant_is_refused()
    {
        var (store, tenant, db) = await SetUpAsync();
        var reservation = await store.TryReserveAsync(tenant, 300, CancellationToken);

        await Assert.ThrowsAsync<ArgumentException>(() => store.SettleAsync(reservation!, 250, Log(Guid.NewGuid())));
        await Assert.ThrowsAsync<ArgumentException>(() => store.ReleaseAsync(reservation!, Log(Guid.NewGuid())));

        Assert.Equal((0, 300), await UsageAsync(db, tenant, Today));
    }

    [Fact]
    public async Task Releasing_twice_fails_instead_of_going_negative()
    {
        var (store, tenant, db) = await SetUpAsync();
        var reservation = await store.TryReserveAsync(tenant, 300, CancellationToken);
        await store.ReleaseAsync(reservation!, Log(tenant));

        await Assert.ThrowsAsync<PostgresException>(() => store.ReleaseAsync(reservation!, Log(tenant)));

        Assert.Equal((0, 0), await UsageAsync(db, tenant, Today));
        Assert.Single(await db.RequestLog.AsNoTracking().ToListAsync(CancellationToken));
    }

    [Fact]
    public async Task Settle_or_release_without_a_row_for_the_day_fails_and_writes_no_log_row()
    {
        var (store, tenant, db) = await SetUpAsync();
        var missing = new Reservation(tenant, Today, 0);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SettleAsync(missing, 10, Log(tenant)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ReleaseAsync(missing, Log(tenant)));

        // The budget and the log never disagree (SPEC §5.4).
        Assert.Empty(await db.RequestLog.AsNoTracking().ToListAsync(CancellationToken));
    }

    [Fact]
    public async Task Settle_gives_up_after_its_timeout_and_changes_nothing()
    {
        var (store, tenant, db) = await SetUpAsync(timeoutSeconds: 1);
        var reservation = await store.TryReserveAsync(tenant, 300, CancellationToken);

        await using (var locker = new NpgsqlConnection(db.Database.GetConnectionString()))
        {
            await locker.OpenAsync(CancellationToken);
            await using var transaction = await locker.BeginTransactionAsync(CancellationToken);
            await using var lockRow = new NpgsqlCommand("SELECT 1 FROM daily_usage FOR UPDATE", locker, transaction);
            await lockRow.ExecuteNonQueryAsync(CancellationToken);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.SettleAsync(reservation!, 250, Log(tenant)));
        }

        Assert.Equal((0, 300), await UsageAsync(db, tenant, Today));
        Assert.Empty(await db.RequestLog.AsNoTracking().ToListAsync(CancellationToken));
    }

    [Fact]
    public async Task Reserve_honours_a_cancellation_that_arrives_before_the_statement_is_sent()
    {
        var (store, tenant, db) = await SetUpAsync();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.TryReserveAsync(tenant, 300, cancelled.Token));

        Assert.Null(await FindUsageAsync(db, tenant, Today));
    }

    [Fact]
    public async Task Huge_usage_saturates_instead_of_overflowing()
    {
        var (store, tenant, db) = await SetUpAsync(dailyLimit: long.MaxValue);
        var first = await store.TryReserveAsync(tenant, long.MaxValue, CancellationToken);
        Assert.NotNull(first);
        // used + reserved + estimate would overflow bigint; the comparison is numeric, so it is just refused.
        Assert.Null(await store.TryReserveAsync(tenant, long.MaxValue, CancellationToken));

        await store.SettleAsync(first!, long.MaxValue, Log(tenant));
        var second = await store.TryReserveAsync(tenant, 0, CancellationToken);
        await store.SettleAsync(second!, long.MaxValue, Log(tenant));

        Assert.Equal((long.MaxValue, 0), await UsageAsync(db, tenant, Today));
    }

    [Fact]
    public async Task Settle_completes_even_if_the_request_was_cancelled()
    {
        var (store, tenant, db) = await SetUpAsync();
        using var request = new CancellationTokenSource();
        var reservation = await store.TryReserveAsync(tenant, 300, request.Token);

        await request.CancelAsync();
        await store.SettleAsync(reservation!, 250, Log(tenant));

        Assert.Equal((250, 0), await UsageAsync(db, tenant, Today));
    }

    [Fact]
    public async Task Reservation_whose_client_left_during_the_reserve_is_released_at_once()
    {
        var (store, tenant, db) = await SetUpAsync();
        using var request = new CancellationTokenSource();
        var reservation = await store.TryReserveAsync(tenant, 300, request.Token);
        await request.CancelAsync(); // the client disconnected while the reserve statement ran

        var aborted = await store.ReleaseIfAbortedAsync(
            reservation!, Log(tenant, statusCode: 499, errorCode: "client_disconnected", provider: null), request.Token);

        Assert.True(aborted);
        Assert.Equal((0, 0), await UsageAsync(db, tenant, Today));
        var row = Assert.Single(await db.RequestLog.AsNoTracking().ToListAsync(CancellationToken));
        Assert.Equal("client_disconnected", row.ErrorCode);
    }

    [Fact]
    public async Task Reservation_of_a_connected_client_is_kept()
    {
        var (store, tenant, db) = await SetUpAsync();
        var reservation = await store.TryReserveAsync(tenant, 300, CancellationToken);

        var aborted = await store.ReleaseIfAbortedAsync(reservation!, Log(tenant), CancellationToken);

        Assert.False(aborted);
        Assert.Equal((0, 300), await UsageAsync(db, tenant, Today));
        Assert.Empty(await db.RequestLog.AsNoTracking().ToListAsync(CancellationToken));
    }

    private async Task<(BudgetStore Store, Guid Tenant, WeirDbContext Db)> SetUpAsync(
        long dailyLimit = Limit, int timeoutSeconds = 5)
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        await TestTenants.CreateAsync(connectionString, "demo", ["fast"], CancellationToken, dailyTokenLimit: dailyLimit);
        var db = PostgresFixture.CreateDbContext(connectionString);
        var tenant = await db.Tenants.Where(t => t.Name == "demo").Select(t => t.Id).SingleAsync(CancellationToken);
        var store = new BudgetStore(db, _clock, Options.Create(new BudgetOptions { TimeoutSeconds = timeoutSeconds }));
        return (store, tenant, db);
    }

    private static async Task<(long Used, long Reserved)> UsageAsync(WeirDbContext db, Guid tenant, DateOnly day) =>
        await FindUsageAsync(db, tenant, day) ?? throw new InvalidOperationException($"No usage row for {day}.");

    private static async Task<(long Used, long Reserved)?> FindUsageAsync(WeirDbContext db, Guid tenant, DateOnly day)
    {
        var row = await db.DailyUsage.AsNoTracking()
            .SingleOrDefaultAsync(u => u.TenantId == tenant && u.Day == day, CancellationToken);
        return row is null ? null : (row.UsedTokens, row.ReservedTokens);
    }

    private static RequestLog Log(
        Guid tenant,
        int statusCode = 200,
        string? errorCode = null,
        string? provider = "primary",
        long? promptTokens = null,
        long? completionTokens = null) => new()
        {
            TenantId = tenant,
            Alias = "fast",
            Provider = provider,
            Model = "model-a",
            StatusCode = statusCode,
            ErrorCode = errorCode,
            PromptTokens = promptTokens,
            CompletionTokens = completionTokens,
            EstimatedTokens = 300,
            CostUsd = 0.000123m,
            LatencyMs = 42,
            Attempts = 1,
        };
}
