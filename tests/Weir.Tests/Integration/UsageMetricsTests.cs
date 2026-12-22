using System.Net;
using Weir.Gateway.Usage;
using Weir.Tests.Infrastructure;
using ManualClock = Microsoft.Extensions.Time.Testing.FakeTimeProvider;

namespace Weir.Tests.Integration;

/// <summary>
/// The per-attempt metrics (SPEC §5.7, ADR-0004): <c>weir.tokens</c> and <c>weir.cost.usd</c> under the provider and
/// model that billed them, <c>weir.fallbacks</c>, <c>weir.upstream.duration</c> and <c>weir.pricing.missing</c>.
/// BudgetGateway prices only the primary's <c>fast</c> model ($1 in, $2 out per million); the secondary is unpriced.
/// </summary>
public sealed class UsageMetricsTests(PostgresFixture postgres) : IDisposable
{
    // 100 in, 50 out.
    private const string CompletionBody = """
        {"id":"chatcmpl-1","object":"chat.completion","choices":[],"usage":{"prompt_tokens":100,"completion_tokens":50,"total_tokens":150}}
        """;

    private readonly List<IDisposable> _recorders = [];

    public void Dispose()
    {
        foreach (var recorder in _recorders)
        {
            recorder.Dispose();
        }
    }

    [Fact]
    public async Task Successful_attempt_counts_tokens_and_cost_under_its_provider_and_model()
    {
        await using var gateway = await BudgetGateway.StartAsync(postgres, new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody));
        var (tokens, cost, fallbacks, duration, missing) = Record(gateway);

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([("input", 100d), ("output", 50d)], TokensOf(tokens, "primary"));
        Assert.All(tokens.Measurements, m =>
        {
            Assert.Equal("demo", m.Tag("weir.tenant"));
            Assert.Equal("primary-fast-model", m.Tag("weir.model"));
        });
        var spent = Assert.Single(cost.Measurements);
        Assert.Equal(0.0002, spent.Value, precision: 10); // (100 × $1 + 50 × $2) / 1e6
        Assert.Equal("primary", spent.Tag("weir.provider"));
        Assert.Empty(fallbacks.Measurements);
        Assert.Empty(missing.Measurements);
        var attempt = Assert.Single(duration.Measurements);
        Assert.Equal("primary", attempt.Tag("weir.provider"));
        Assert.Null(attempt.Tag("error.type"));
    }

    [Fact]
    public async Task Fallback_on_429_is_counted_and_tokens_go_to_the_secondary()
    {
        var primary = new FakeProvider().RespondWith(HttpStatusCode.TooManyRequests, "{}");
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary, secondary: secondary);
        var (tokens, cost, fallbacks, duration, missing) = Record(gateway);

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var fallback = Assert.Single(fallbacks.Measurements);
        Assert.Equal(1, fallback.Value);
        Assert.Equal("fast", fallback.Tag("weir.alias"));
        Assert.Equal("primary", fallback.Tag("weir.from_provider"));
        Assert.Equal("rate_limited", fallback.Tag("weir.fallback.reason"));
        Assert.Empty(TokensOf(tokens, "primary"));
        Assert.Equal([("input", 100d), ("output", 50d)], TokensOf(tokens, "secondary"));
        // The secondary's model has no price: no cost, one missing-price count.
        Assert.Empty(cost.Measurements);
        var unpriced = Assert.Single(missing.Measurements);
        Assert.Equal(1, unpriced.Value);
        Assert.Equal("secondary", unpriced.Tag("weir.provider"));
        Assert.Equal("secondary-fast-model", unpriced.Tag("weir.model"));
        Assert.Equal(["429", null], duration.Measurements.Select(m => m.Tag("error.type")));
        Assert.Equal(["primary", "secondary"], duration.Measurements.Select(m => m.Tag("weir.provider")));
    }

    [Fact]
    public async Task Attempt_billed_at_the_estimate_before_a_fallback_counts_its_tokens_under_the_primary()
    {
        // ADR-0003: the primary may have billed the attempt it timed out on.
        var primary = new FakeProvider().Hang();
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        var settings = BudgetGateway.Settings();
        settings["Weir:Timeouts:AttemptSeconds"] = "0.4";
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary, settings: settings, secondary: secondary);
        var estimate = gateway.EstimateParts(BudgetGateway.RequestBody);
        var (tokens, cost, fallbacks, duration, _) = Record(gateway);

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            [("input", (double)estimate.PromptTokens), ("output", (double)estimate.CompletionTokens)],
            TokensOf(tokens, "primary"));
        Assert.Equal([("input", 100d), ("output", 50d)], TokensOf(tokens, "secondary"));
        Assert.Equal("primary", Assert.Single(cost.Measurements).Tag("weir.provider"));
        Assert.Equal("timeout", Assert.Single(fallbacks.Measurements).Tag("weir.fallback.reason"));
        Assert.Equal(["timeout", null], duration.Measurements.Select(m => m.Tag("error.type")));
    }

    [Fact]
    public async Task Skipping_an_open_circuit_is_a_fallback_but_not_an_attempt()
    {
        var primary = new FakeProvider().RespondWith(HttpStatusCode.InternalServerError, "{}");
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        var settings = BudgetGateway.Settings();
        settings["Weir:CircuitBreaker:MinimumThroughput"] = "2";
        settings["Weir:CircuitBreaker:FailureRatio"] = "0.5";
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary, settings: settings, secondary: secondary);
        const string WriterBody = """{"model":"writer","messages":[{"role":"user","content":"hi"}]}""";
        for (var i = 0; i < 2; i++)
        {
            // "writer" has only the primary: two 500s open its circuit, with no fallback to count.
            using var opening = await gateway.PostAsync(WriterBody);
            Assert.Equal(HttpStatusCode.BadGateway, opening.StatusCode);
        }

        var (_, _, fallbacks, duration, _) = Record(gateway);

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var fallback = Assert.Single(fallbacks.Measurements);
        Assert.Equal("circuit_open", fallback.Tag("weir.fallback.reason"));
        Assert.Equal("primary", fallback.Tag("weir.from_provider"));
        Assert.Equal("secondary", Assert.Single(duration.Measurements).Tag("weir.provider"));
    }

    [Fact]
    public async Task No_fallback_is_counted_when_the_budget_refuses_the_next_target()
    {
        // The primary times out after its body was sent and is billed at the estimate; then the re-reservation for the
        // secondary is refused, so the request moves on to no target (code review of step 8).
        var primary = new FakeProvider().Hang();
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        var settings = BudgetGateway.Settings();
        settings["Weir:Timeouts:AttemptSeconds"] = "0.4";
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary, settings: settings, secondary: secondary);
        var estimate = gateway.Estimate(BudgetGateway.RequestBody);
        await gateway.SeedUsageAsync(BudgetGateway.Limit - estimate - (estimate / 2));
        var (tokens, _, fallbacks, _, _) = Record(gateway);

        using var response = await gateway.PostAsync();

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.TooManyRequests, "rate_limit_error", "budget_exceeded");
        Assert.Empty(secondary.Requests);
        Assert.Empty(fallbacks.Measurements);
        Assert.Equal(estimate, (long)tokens.Measurements.Where(m => m.Tag("weir.provider") == "primary").Sum(m => m.Value));
    }

    [Fact]
    public async Task Attempt_cut_off_by_the_overall_deadline_is_billed_and_marked_cancelled()
    {
        // The primary times out at 0.4 s (billed, fallback); the deadline at 0.7 s cuts the secondary off mid-call.
        // The test drives the gateway's timers (TimeoutTests explains why).
        var clock = new ManualClock(BudgetGateway.Now);
        var primaryCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondaryCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var primary = new FakeProvider().Hang(primaryCalled);
        var secondary = new FakeProvider().Hang(secondaryCalled);
        var settings = BudgetGateway.Settings();
        settings["Weir:Timeouts:AttemptSeconds"] = "0.4";
        settings["Weir:Timeouts:OverallSeconds"] = "0.7";
        await using var gateway = await BudgetGateway.StartAsync(
            postgres, primary, settings: settings, secondary: secondary, clock: clock);
        var estimate = gateway.EstimateParts(BudgetGateway.RequestBody);
        var (tokens, _, fallbacks, duration, _) = Record(gateway);

        var sending = gateway.PostAsync();
        await primaryCalled.Task.WaitAsync(BudgetGateway.WaitLimit, TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(0.4)); // the primary's attempt timeout
        await secondaryCalled.Task.WaitAsync(BudgetGateway.WaitLimit, TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(0.3)); // the overall deadline; the secondary's own timeout is at 0.8 s
        using var response = await sending;

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_unavailable");
        List<(string, double)> atEstimate = [("input", estimate.PromptTokens), ("output", estimate.CompletionTokens)];
        Assert.Equal(atEstimate, TokensOf(tokens, "primary"));
        Assert.Equal(atEstimate, TokensOf(tokens, "secondary"));
        Assert.Equal(["timeout", "cancelled"], duration.Measurements.Select(m => m.Tag("error.type")));
        Assert.Equal([0.4, 0.3], duration.Measurements.Select(m => m.Value)); // durations on the driven clock
        Assert.Equal("timeout", Assert.Single(fallbacks.Measurements).Tag("weir.fallback.reason"));
    }

    private static List<(string Type, double Value)> TokensOf(MetricRecorder tokens, string provider) =>
        [.. tokens.Measurements
            .Where(m => m.Tag("weir.provider") == provider)
            .Select(m => (m.Tag("weir.token.type")!, m.Value))];

    private (MetricRecorder Tokens, MetricRecorder Cost, MetricRecorder Fallbacks, MetricRecorder Duration, MetricRecorder Missing)
        Record(BudgetGateway gateway)
    {
        MetricRecorder For(string instrument)
        {
            var recorder = new MetricRecorder(gateway.Services, WeirMetrics.MeterName, instrument);
            _recorders.Add(recorder);
            return recorder;
        }

        return (For("weir.tokens"), For("weir.cost.usd"), For("weir.fallbacks"), For("weir.upstream.duration"),
            For("weir.pricing.missing"));
    }
}
