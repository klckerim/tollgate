using System.Diagnostics;
using System.Net;
using Weir.Tests.Infrastructure;
using ManualClock = Microsoft.Extensions.Time.Testing.FakeTimeProvider;

namespace Weir.Tests.Integration;

/// <summary>
/// Per-attempt timeout and overall deadline (SPEC §5.5) with the billing rules of ADR-0003: acceptance criteria 12
/// (timeout), 12b and 15 (timed-out targets). Small timeouts from configuration keep every test under a few seconds.
/// The overall-deadline tests drive the gateway's timers with a <see cref="ManualClock"/>: each step waits until a
/// fake provider has the call, then advances time, so no real-time window decides which phase the deadline hits.
/// </summary>
public sealed class TimeoutTests(PostgresFixture postgres)
{
    private const string RequestBody = BudgetGateway.RequestBody;
    private const string CompletionBody = """
        {"id":"chatcmpl-3","object":"chat.completion","choices":[],"usage":{"prompt_tokens":1000,"completion_tokens":600,"total_tokens":1600}}
        """;

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Primary_timeout_after_the_body_was_sent_settles_its_estimate_and_the_secondary_serves()
    {
        // AC 12 (timeout) and AC 12b.
        var primary = new FakeProvider().Hang();
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await StartAsync(primary, secondary, attemptSeconds: 0.5);
        var estimate = gateway.Estimate(RequestBody);

        var elapsed = Stopwatch.StartNew();
        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.InRange(elapsed.Elapsed, TimeSpan.FromSeconds(0.5), BudgetGateway.WaitLimit);
        Assert.Equal("secondary", Header(response, "x-weir-provider"));
        Assert.Equal("2", Header(response, "x-weir-attempts"));
        Assert.Equal(1, primary.CancelledCalls); // the timed-out call was cancelled, not left running
        Assert.Equal((estimate + 1_600, 0), await gateway.UsageAsync());

        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(200, row.StatusCode);
        Assert.Equal(2, row.Attempts);
        Assert.True(row.FallbackUsed);
        Assert.True(row.UsageEstimated);
        Assert.Equal(estimate + 1_600, row.PromptTokens + row.CompletionTokens);
    }

    [Fact]
    public async Task Primary_timeout_whose_new_reservation_is_refused_returns_429_without_calling_the_secondary()
    {
        // AC 12b, second half.
        var primary = new FakeProvider().Hang();
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await StartAsync(primary, secondary, attemptSeconds: 0.5);
        var estimate = gateway.Estimate(RequestBody);
        await gateway.SeedUsageAsync(used: BudgetGateway.Limit - (2 * estimate) + 1);

        using var response = await gateway.PostAsync();

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.TooManyRequests, "rate_limit_error", "budget_exceeded");
        Assert.Empty(secondary.Requests);
        Assert.Equal((BudgetGateway.Limit - estimate + 1, 0), await gateway.UsageAsync()); // used grew by one estimate
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(1, row.Attempts);
        Assert.True(row.UsageEstimated);
    }

    [Fact]
    public async Task Primary_timeout_before_the_body_was_sent_releases_and_the_secondary_serves()
    {
        var primary = new FakeProvider().WithoutReadingBody().Hang();
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await StartAsync(primary, secondary, attemptSeconds: 0.5);

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal((1_600, 0), await gateway.UsageAsync()); // the primary can't have billed
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(2, row.Attempts);
        Assert.False(row.UsageEstimated);
    }

    [Fact]
    public async Task All_targets_timing_out_returns_502_and_settles_one_estimate_per_target()
    {
        // AC 15: targets that timed out after their body was sent are settled at the estimate, not released.
        var primary = new FakeProvider().Hang();
        var secondary = new FakeProvider().Hang();
        await using var gateway = await StartAsync(primary, secondary, attemptSeconds: 0.4);
        var estimate = gateway.Estimate(RequestBody);

        using var response = await gateway.PostAsync();

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_unavailable");
        Assert.Equal((2 * estimate, 0), await gateway.UsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(502, row.StatusCode);
        Assert.Equal("upstream_unavailable", row.ErrorCode);
        Assert.Equal(2, row.Attempts);
        Assert.True(row.UsageEstimated);
        Assert.Equal(2 * estimate, row.PromptTokens + row.CompletionTokens);
    }

    [Fact]
    public async Task Overall_deadline_ends_the_request_with_502_and_settles_the_attempt_in_flight_once_sent()
    {
        // The primary times out at 0.4 s (billed); the deadline cuts the secondary at 0.7 s, after its body was sent.
        var clock = new ManualClock(BudgetGateway.Now);
        var (primaryCalled, secondaryCalled) = (Signal(), Signal());
        var primary = new FakeProvider().Hang(primaryCalled);
        var secondary = new FakeProvider().Hang(secondaryCalled);
        await using var gateway = await StartAsync(primary, secondary, attemptSeconds: 0.4, overallSeconds: 0.7, clock);
        var estimate = gateway.Estimate(RequestBody);

        var sending = gateway.PostAsync();
        await ArrivalAsync(primaryCalled);
        clock.Advance(TimeSpan.FromSeconds(0.4)); // the primary's attempt timeout
        await ArrivalAsync(secondaryCalled);
        clock.Advance(TimeSpan.FromSeconds(0.3)); // the overall deadline; the secondary's own timeout is at 0.8 s
        using var response = await sending;

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_unavailable");
        Assert.Equal(1, primary.CancelledCalls);
        Assert.Equal(1, secondary.CancelledCalls);
        Assert.Equal((2 * estimate, 0), await gateway.UsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(502, row.StatusCode);
        Assert.Equal("secondary", row.Provider);
        Assert.Equal(2, row.Attempts);
        Assert.True(row.UsageEstimated);
        Assert.Equal(2 * estimate, row.PromptTokens + row.CompletionTokens);
        Assert.Equal(700, row.LatencyMs); // ended by the deadline, on the clock the test drove
    }

    [Fact]
    public async Task Overall_deadline_before_the_body_was_sent_releases_that_attempt()
    {
        // The deadline cuts the secondary before its body went out: only the billed primary counts.
        var clock = new ManualClock(BudgetGateway.Now);
        var (primaryCalled, secondaryCalled) = (Signal(), Signal());
        var primary = new FakeProvider().Hang(primaryCalled);
        var secondary = new FakeProvider().WithoutReadingBody().Hang(secondaryCalled);
        await using var gateway = await StartAsync(primary, secondary, attemptSeconds: 0.4, overallSeconds: 0.7, clock);
        var estimate = gateway.Estimate(RequestBody);

        var sending = gateway.PostAsync();
        await ArrivalAsync(primaryCalled);
        clock.Advance(TimeSpan.FromSeconds(0.4)); // the primary's attempt timeout
        await ArrivalAsync(secondaryCalled);
        clock.Advance(TimeSpan.FromSeconds(0.3)); // the overall deadline
        using var response = await sending;

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_unavailable");
        Assert.Equal(1, secondary.CancelledCalls);
        Assert.Equal((estimate, 0), await gateway.UsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(2, row.Attempts);
        Assert.Equal(estimate, row.PromptTokens + row.CompletionTokens);
    }

    [Fact]
    public async Task Overall_deadline_that_expires_between_attempts_stops_before_the_next_target()
    {
        // The billed primary's settle waits for a row lock until the deadline has passed; then no target is left to try.
        var clock = new ManualClock(BudgetGateway.Now);
        var called = Signal();
        var primary = new FakeProvider().Hang(called);
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await StartAsync(primary, secondary, attemptSeconds: 0.3, overallSeconds: 0.6, clock);
        var estimate = gateway.Estimate(RequestBody);

        var sending = gateway.PostAsync();
        await ArrivalAsync(called);
        await using var holder = await gateway.OpenConnectionAsync();
        await using var transaction = await holder.BeginTransactionAsync(CancellationToken);
        await using (var lockRow = new Npgsql.NpgsqlCommand(
            "SELECT 1 FROM daily_usage WHERE tenant_id = $1 FOR UPDATE", holder, transaction))
        {
            lockRow.Parameters.Add(new Npgsql.NpgsqlParameter { Value = gateway.TenantId });
            await lockRow.ExecuteScalarAsync(CancellationToken);
        }

        clock.Advance(TimeSpan.FromSeconds(0.3)); // the primary's attempt timeout, while the row is locked
        await gateway.WaitUntilAStatementWaitsForALockAsync(); // the settle of the timed-out primary
        clock.Advance(TimeSpan.FromSeconds(0.3)); // the overall deadline passes while the settle waits
        await transaction.RollbackAsync(CancellationToken);
        using var response = await sending;

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_unavailable");
        Assert.Empty(secondary.Requests);
        Assert.Equal((estimate, 0), await gateway.UsageAsync()); // billed once, nothing reserved again
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(1, row.Attempts);
        Assert.True(row.UsageEstimated);
    }

    [Fact]
    public async Task Timeout_while_reading_a_success_body_returns_502_upstream_invalid_response_without_fallback()
    {
        // The 2xx status says the provider did the work; another call could bill twice (SPEC §5.1).
        var primary = new FakeProvider().RespondWith(_ => FakeProvider.BrokenBody(HttpStatusCode.OK));
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await StartAsync(primary, secondary, attemptSeconds: 0.5);
        var estimate = gateway.Estimate(RequestBody);

        using var response = await gateway.PostAsync();

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_invalid_response");
        Assert.Empty(secondary.Requests);
        Assert.Equal((estimate, 0), await gateway.UsageAsync());
        Assert.True(Assert.Single(await gateway.LogRowsAsync()).UsageEstimated);
    }

    [Fact]
    public async Task Timeout_while_reading_a_failure_body_falls_back_and_releases()
    {
        var primary = new FakeProvider().RespondWith(_ => FakeProvider.BrokenBody(HttpStatusCode.InternalServerError));
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await StartAsync(primary, secondary, attemptSeconds: 0.5);

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal((1_600, 0), await gateway.UsageAsync());
    }

    private static string Header(HttpResponseMessage response, string name) => Assert.Single(response.Headers.GetValues(name));

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Waits (on the real clock, as a safety net only) until a fake provider has the call.</summary>
    private static Task ArrivalAsync(TaskCompletionSource called) =>
        called.Task.WaitAsync(BudgetGateway.WaitLimit, CancellationToken);

    private Task<BudgetGateway> StartAsync(
        FakeProvider primary,
        FakeProvider secondary,
        double attemptSeconds,
        double overallSeconds = 5,
        TimeProvider? clock = null)
    {
        var settings = BudgetGateway.Settings();
        settings["Weir:Timeouts:AttemptSeconds"] = attemptSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        settings["Weir:Timeouts:OverallSeconds"] = overallSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return BudgetGateway.StartAsync(postgres, primary, settings: settings, secondary: secondary, clock: clock);
    }
}
