using System.Globalization;
using System.Net;
using Microsoft.Extensions.Time.Testing;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>
/// One circuit breaker per provider (SPEC §5.5): acceptance criteria 13 and 13b, and what counts as a failure. The
/// breaker opens after two failed attempts in a row here (MinimumThroughput 2, FailureRatio 0.5); the app's clock is
/// fixed, so a circuit stays open until a test moves the clock past <c>BreakSeconds</c>.
/// </summary>
public sealed class CircuitBreakerTests(PostgresFixture postgres)
{
    private const string FastBody = BudgetGateway.RequestBody;
    private const string WriterBody = """{"model":"writer","messages":[{"role":"user","content":"hi"}]}""";
    private const string SmartBody = """{"model":"smart","messages":[{"role":"user","content":"hi"}]}""";
    private const string CompletionBody = """
        {"id":"chatcmpl-4","object":"chat.completion","choices":[],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}
        """;

    private const int BreakSeconds = 30;

    [Fact]
    public async Task Open_primary_circuit_skips_the_primary_and_the_secondary_serves_with_one_attempt()
    {
        // AC 13.
        var primary = new FakeProvider().RespondWith(HttpStatusCode.InternalServerError, "{}");
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await StartAsync(primary, secondary);
        await OpenPrimaryCircuitAsync(gateway);
        Assert.Equal(2, primary.Requests.Count);

        using var response = await gateway.PostAsync(FastBody);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, primary.Requests.Count); // skipped without a call
        Assert.Equal("secondary", Header(response, "x-weir-provider"));
        Assert.Equal("1", Header(response, "x-weir-attempts"));
        var row = (await gateway.LogRowsAsync()).OrderBy(r => r.Id).Last();
        Assert.Equal(200, row.StatusCode);
        Assert.Equal("secondary", row.Provider);
        Assert.Equal(1, row.Attempts);
        Assert.True(row.FallbackUsed);
    }

    [Fact]
    public async Task Every_target_open_returns_503_upstream_circuit_open_without_a_call_and_releases()
    {
        // AC 13b: "writer" has only the primary.
        var primary = new FakeProvider().RespondWith(HttpStatusCode.InternalServerError, "{}");
        await using var gateway = await StartAsync(primary, new FakeProvider());
        await OpenPrimaryCircuitAsync(gateway);
        var (usedBefore, _) = await gateway.UsageAsync();

        using var response = await gateway.PostAsync(WriterBody);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.ServiceUnavailable, "api_error", "upstream_circuit_open");
        Assert.Equal(TimeSpan.FromSeconds(BreakSeconds), response.Headers.RetryAfter?.Delta);
        Assert.Equal(2, primary.Requests.Count);
        Assert.Equal((usedBefore, 0), await gateway.UsageAsync()); // released
        var row = (await gateway.LogRowsAsync()).OrderBy(r => r.Id).Last();
        Assert.Equal(503, row.StatusCode);
        Assert.Equal("upstream_circuit_open", row.ErrorCode);
        Assert.Equal("writer", row.Alias);
        Assert.Null(row.Provider);
        Assert.Equal(0, row.Attempts);
    }

    [Fact]
    public async Task Failed_target_then_open_target_returns_502_upstream_unavailable()
    {
        // The secondary's circuit is opened through "smart" (secondary only); then "fast" fails on the primary.
        var primary = new FakeProvider().RespondWith(HttpStatusCode.InternalServerError, "{}");
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.ServiceUnavailable, "{}");
        await using var gateway = await StartAsync(primary, secondary, aliases: ["fast", "smart"]);
        for (var i = 0; i < 2; i++)
        {
            using var opening = await gateway.PostAsync(SmartBody);
        }

        using var response = await gateway.PostAsync(FastBody);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_unavailable");
        Assert.Equal(2, secondary.Requests.Count); // only the two that opened it
        var row = (await gateway.LogRowsAsync()).OrderBy(r => r.Id).Last();
        Assert.Equal("primary", row.Provider);
        Assert.Equal(1, row.Attempts);
    }

    [Theory]
    [InlineData("500")]
    [InlineData("429")]
    [InlineData("408")]
    [InlineData("401")]
    [InlineData("402")]
    [InlineData("403")]
    [InlineData("407")]
    [InlineData("connection")]
    [InlineData("timeout")]
    [InlineData("stalled 2xx body")]
    [InlineData("reset 2xx body")]
    public async Task Breaker_counts_failures_the_table_marks(string failure)
    {
        var primary = Failing(new FakeProvider(), failure);
        await using var gateway = await StartAsync(primary, new FakeProvider(), attemptSeconds: 0.3);
        await OpenPrimaryCircuitAsync(gateway);

        using var response = await gateway.PostAsync(WriterBody);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.ServiceUnavailable, "api_error", "upstream_circuit_open");
        Assert.Equal(2, primary.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public async Task Breaker_ignores_statuses_the_table_does_not_mark(HttpStatusCode status)
    {
        var primary = new FakeProvider().RespondWith(status, """{"error":{"message":"no"}}""");
        await using var gateway = await StartAsync(primary, new FakeProvider());

        for (var i = 0; i < 4; i++)
        {
            using var response = await gateway.PostAsync(WriterBody);
        }

        Assert.Equal(4, primary.Requests.Count); // never skipped
    }

    [Fact]
    public async Task Invalid_success_body_does_not_count_as_a_breaker_failure()
    {
        var primary = new FakeProvider().RespondWith(HttpStatusCode.OK, "<html>not json</html>");
        await using var gateway = await StartAsync(primary, new FakeProvider());

        for (var i = 0; i < 4; i++)
        {
            using var response = await gateway.PostAsync(WriterBody);
            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        }

        Assert.Equal(4, primary.Requests.Count);
    }

    [Fact]
    public async Task Open_circuit_lets_a_probe_through_after_the_break_and_closes_when_it_succeeds()
    {
        var clock = new FakeTimeProvider(BudgetGateway.Now);
        var primary = new FakeProvider().RespondWith(HttpStatusCode.InternalServerError, "{}");
        await using var gateway = await StartAsync(primary, new FakeProvider(), clock: clock);
        await OpenPrimaryCircuitAsync(gateway);

        primary.RespondWith(HttpStatusCode.OK, CompletionBody);
        clock.Advance(TimeSpan.FromSeconds(BreakSeconds - 1));
        using (var stillOpen = await gateway.PostAsync(WriterBody))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, stillOpen.StatusCode);
        }

        clock.Advance(TimeSpan.FromSeconds(2));
        using (var probe = await gateway.PostAsync(WriterBody))
        {
            Assert.Equal(HttpStatusCode.OK, probe.StatusCode);
        }

        using var closed = await gateway.PostAsync(WriterBody);

        Assert.Equal(HttpStatusCode.OK, closed.StatusCode);
        Assert.Equal(4, primary.Requests.Count);
    }

    [Fact]
    public async Task Breakers_are_per_provider()
    {
        var primary = new FakeProvider().RespondWith(HttpStatusCode.InternalServerError, "{}");
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await StartAsync(primary, secondary, aliases: ["fast", "writer", "smart"]);
        await OpenPrimaryCircuitAsync(gateway);

        using var response = await gateway.PostAsync(SmartBody);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static string Header(HttpResponseMessage response, string name) => Assert.Single(response.Headers.GetValues(name));

    private static FakeProvider Failing(FakeProvider provider, string failure) => failure switch
    {
        "connection" => provider.WithoutReadingBody().Throw(new HttpRequestException("connection refused")),
        "timeout" => provider.Hang(),
        // The status arrives, the body doesn't: answered 502 without a fallback, but the provider failed.
        "stalled 2xx body" => provider.RespondWith(_ => FakeProvider.BrokenBody(HttpStatusCode.OK)),
        "reset 2xx body" => provider.RespondWith(
            _ => FakeProvider.BrokenBody(HttpStatusCode.OK, new IOException("connection reset"))),
        _ => provider.RespondWith((HttpStatusCode)int.Parse(failure, CultureInfo.InvariantCulture), "{}"),
    };

    /// <summary>Two failed attempts on the primary through "writer" (primary only): enough to open it here.</summary>
    private static async Task OpenPrimaryCircuitAsync(BudgetGateway gateway)
    {
        for (var i = 0; i < 2; i++)
        {
            using var response = await gateway.PostAsync(WriterBody);
            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        }
    }

    private Task<BudgetGateway> StartAsync(
        FakeProvider primary,
        FakeProvider secondary,
        double attemptSeconds = 5,
        FakeTimeProvider? clock = null,
        string[]? aliases = null)
    {
        var settings = BudgetGateway.Settings();
        settings["Weir:Timeouts:AttemptSeconds"] = attemptSeconds.ToString(CultureInfo.InvariantCulture);
        settings["Weir:CircuitBreaker:MinimumThroughput"] = "2";
        settings["Weir:CircuitBreaker:FailureRatio"] = "0.5";
        settings["Weir:CircuitBreaker:SamplingSeconds"] = "30";
        settings["Weir:CircuitBreaker:BreakSeconds"] = BreakSeconds.ToString(CultureInfo.InvariantCulture);
        return BudgetGateway.StartAsync(
            postgres, primary, settings: settings, secondary: secondary, clock: clock, aliases: aliases);
    }
}
