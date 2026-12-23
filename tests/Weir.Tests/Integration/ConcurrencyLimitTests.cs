using System.Net;
using Weir.Gateway.Endpoints;
using Weir.Gateway.Usage;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>
/// The global concurrent-request limit on <c>/v1/chat/completions</c> (SPEC §5.3): over the limit → <c>503
/// server_overloaded</c> with <c>Retry-After</c>, before the body is read and before any reservation; counted in
/// metrics, no log row.
/// </summary>
public sealed class ConcurrencyLimitTests(PostgresFixture postgres)
{
    private const string CompletionBody = """
        {"id":"chatcmpl-1","object":"chat.completion","choices":[],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}
        """;

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Chat_completion_over_the_concurrency_limit_gets_503_with_retry_after_and_no_reservation()
    {
        var called = new TaskCompletionSource();
        var primary = new FakeProvider().Hang(called);
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary, settings: Settings(maxRequests: 1));
        using var firstClientGone = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        var first = gateway.PostAsync(cancellationToken: firstClientGone.Token);
        await called.Task.WaitAsync(BudgetGateway.WaitLimit, CancellationToken);

        using var second = await gateway.PostAsync();

        await OpenAiErrorAssert.HasErrorAsync(second, HttpStatusCode.ServiceUnavailable, "api_error", "server_overloaded");
        Assert.Equal(TimeSpan.FromSeconds(1), second.Headers.RetryAfter?.Delta);
        Assert.Single(primary.Requests);
        // Only the first request's reservation is held: the second was refused before it reserved anything.
        Assert.Equal((0, gateway.Estimate(BudgetGateway.RequestBody)), await gateway.UsageAsync());
        Assert.Empty(await gateway.LogRowsAsync());

        await firstClientGone.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        // The first request's own row (499); the rejected one never gets one.
        Assert.Equal(ChatCompletionHandler.ClientDisconnected, (await gateway.WaitForLogRowAsync()).ErrorCode);
    }

    [Fact]
    public async Task Concurrency_limit_rejection_is_counted_in_metrics_with_its_own_outcome()
    {
        var called = new TaskCompletionSource();
        await using var gateway = await BudgetGateway.StartAsync(
            postgres, new FakeProvider().Hang(called), settings: Settings(maxRequests: 1));
        using var firstClientGone = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        var first = gateway.PostAsync(cancellationToken: firstClientGone.Token);
        await called.Task.WaitAsync(BudgetGateway.WaitLimit, CancellationToken);
        using var requests = new MetricRecorder(gateway.Services, WeirMetrics.MeterName, "weir.requests");

        using var second = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, second.StatusCode);
        var measurement = Assert.Single(requests.Measurements);
        Assert.Equal("server_overloaded", measurement.Tag("weir.outcome"));
        Assert.Equal("demo", measurement.Tag("weir.tenant"));
        Assert.Null(measurement.Tag("weir.alias"));
        await firstClientGone.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
    }

    [Fact]
    public async Task Concurrency_slot_is_freed_when_a_request_ends()
    {
        var called = new TaskCompletionSource();
        var primary = new FakeProvider().Hang(called);
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary, settings: Settings(maxRequests: 1));
        using var firstClientGone = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        var first = gateway.PostAsync(cancellationToken: firstClientGone.Token);
        await called.Task.WaitAsync(BudgetGateway.WaitLimit, CancellationToken);
        await firstClientGone.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        // The server finishes the abandoned request on its own; its log row is written just before the slot is freed.
        await gateway.WaitForLogRowAsync();
        primary.RespondWith(HttpStatusCode.OK, CompletionBody);

        using var next = await WaitForNonOverloadedAsync(gateway);
        using var after = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
    }

    [Fact]
    public async Task Models_requests_are_not_held_back_by_the_chat_completion_limit()
    {
        var called = new TaskCompletionSource();
        await using var gateway = await BudgetGateway.StartAsync(
            postgres, new FakeProvider().Hang(called), settings: Settings(maxRequests: 1));
        using var firstClientGone = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        var first = gateway.PostAsync(cancellationToken: firstClientGone.Token);
        await called.Task.WaitAsync(BudgetGateway.WaitLimit, CancellationToken);

        using var models = await gateway.GetAsync("/v1/models");

        Assert.Equal(HttpStatusCode.OK, models.StatusCode);
        await firstClientGone.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    public void A_concurrency_limit_that_is_not_positive_fails_at_startup(string maxRequests)
    {
        var settings = TestSettings.Gateway();
        settings["Weir:ConcurrencyLimit:MaxRequests"] = maxRequests;
        using var app = new WeirAppFactory(WeirAppFactory.UnreachableDatabase, settings);

        var exception = Assert.ThrowsAny<Exception>(() => app.CreateClient());

        Assert.Contains("Weir:ConcurrencyLimit:MaxRequests must be positive", exception.ToString(), StringComparison.Ordinal);
    }

    private static Dictionary<string, string?> Settings(int maxRequests)
    {
        var settings = BudgetGateway.Settings();
        settings["Weir:ConcurrencyLimit:MaxRequests"] = maxRequests.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return settings;
    }

    /// <summary>
    /// The abandoned request's slot is freed once its middleware unwinds, a moment after its log row is written: retry
    /// a 503 for a short while instead of racing it.
    /// </summary>
    private static async Task<HttpResponseMessage> WaitForNonOverloadedAsync(BudgetGateway gateway)
    {
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var response = await gateway.PostAsync();
            if (response.StatusCode != HttpStatusCode.ServiceUnavailable || deadline.Elapsed > BudgetGateway.WaitLimit)
            {
                return response;
            }

            response.Dispose();
            await Task.Delay(20, CancellationToken);
        }
    }
}
