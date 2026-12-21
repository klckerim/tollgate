using System.Globalization;
using System.Net;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>
/// The attempt loop over an alias's targets (SPEC §5.5): acceptance criteria 11, 12, 12b, 14 and 15, with the budget
/// rules of ADR-0003. <c>fast</c> is primary, then secondary.
/// </summary>
public sealed class FallbackTests(PostgresFixture postgres)
{
    private const string RequestBody = BudgetGateway.RequestBody;

    // 1,600 tokens billed: 1,000 in, 600 out.
    private const string CompletionBody = """
        {"id":"chatcmpl-2","object":"chat.completion","choices":[],"usage":{"prompt_tokens":1000,"completion_tokens":600,"total_tokens":1600}}
        """;

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Fallback_on_primary_429_uses_secondary()
    {
        var primary = new FakeProvider().RespondWith(HttpStatusCode.TooManyRequests, """{"error":{"message":"slow down"}}""");
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await StartAsync(primary, secondary);

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(CompletionBody, await response.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal("secondary", Header(response, "x-weir-provider"));
        Assert.Equal("secondary-fast-model", Header(response, "x-weir-model"));
        Assert.Equal("2", Header(response, "x-weir-attempts"));
        Assert.Single(primary.Requests);
        Assert.Contains("\"model\":\"secondary-fast-model\"", Assert.Single(secondary.Requests).Body, StringComparison.Ordinal);
        // The primary's reservation carried over: only the secondary's usage counts.
        Assert.Equal((1_600, 0), await gateway.UsageAsync());

        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(200, row.StatusCode);
        Assert.Equal("secondary", row.Provider);
        Assert.Equal("secondary-fast-model", row.Model);
        Assert.Equal(2, row.Attempts);
        Assert.True(row.FallbackUsed);
        Assert.False(row.UsageEstimated);
        Assert.Equal(1_000, row.PromptTokens);
        Assert.Equal(600, row.CompletionTokens);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.PaymentRequired)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.ProxyAuthenticationRequired)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.MovedPermanently)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    public async Task Fallback_on_primary_failure_status_uses_secondary_and_bills_only_the_secondary(HttpStatusCode status)
    {
        var primary = new FakeProvider().RespondWith(status, """{"error":{"message":"no"}}""");
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await StartAsync(primary, secondary);

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("secondary", Header(response, "x-weir-provider"));
        Assert.Equal((1_600, 0), await gateway.UsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(2, row.Attempts);
        Assert.True(row.FallbackUsed);
    }

    [Fact]
    public async Task Fallback_on_primary_connection_failure_before_the_body_was_sent_releases_and_uses_secondary()
    {
        var primary = new FakeProvider().WithoutReadingBody().Throw(new HttpRequestException("connection refused"));
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await StartAsync(primary, secondary);

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal((1_600, 0), await gateway.UsageAsync()); // the primary can't have billed
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.False(row.UsageEstimated);
        Assert.Equal(2, row.Attempts);
    }

    [Fact]
    public async Task Billed_attempt_before_fallback_settles_the_estimate_and_reserves_again_for_the_secondary()
    {
        // AC 12b with a connection reset after the body was sent (a timeout is covered with the timeouts).
        var primary = new FakeProvider().Throw(new HttpRequestException("connection reset"));
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        var settings = BudgetGateway.Settings();
        settings["Weir:Pricing:1:Provider"] = "secondary";
        settings["Weir:Pricing:1:Model"] = "secondary-fast-model";
        settings["Weir:Pricing:1:InputPer1M"] = "3";
        settings["Weir:Pricing:1:OutputPer1M"] = "4";
        await using var gateway = await StartAsync(primary, secondary, settings: settings);
        var estimate = gateway.Estimate(RequestBody);
        var tokens = gateway.EstimateParts(RequestBody);

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("2", Header(response, "x-weir-attempts"));
        Assert.Equal(
            (BudgetGateway.Limit - estimate - 1_600).ToString(CultureInfo.InvariantCulture),
            Header(response, "x-weir-budget-remaining"));
        Assert.Equal((estimate + 1_600, 0), await gateway.UsageAsync());

        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(200, row.StatusCode);
        Assert.Equal("secondary", row.Provider);
        Assert.Equal(2, row.Attempts);
        Assert.True(row.FallbackUsed);
        Assert.True(row.UsageEstimated); // part of the request was billed at the estimate
        Assert.Equal(estimate, row.EstimatedTokens);
        Assert.Equal(tokens.PromptTokens + 1_000, row.PromptTokens);
        Assert.Equal(tokens.CompletionTokens + 600, row.CompletionTokens);
        // The primary's estimate at the primary's price, plus the secondary's usage at the secondary's.
        var expectedCost = ((tokens.PromptTokens * 1m) + (tokens.CompletionTokens * 2m) + (1_000 * 3m) + (600 * 4m)) / 1_000_000m;
        Assert.Equal(expectedCost, row.CostUsd);
    }

    [Fact]
    public async Task Billed_attempt_whose_new_reservation_is_refused_returns_429_without_calling_the_secondary()
    {
        var primary = new FakeProvider().Throw(new HttpRequestException("connection reset"));
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await StartAsync(primary, secondary);
        var estimate = gateway.Estimate(RequestBody);
        // Room for one estimate, not for two.
        await gateway.SeedUsageAsync(used: BudgetGateway.Limit - (2 * estimate) + 1);

        using var response = await gateway.PostAsync();

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.TooManyRequests, "rate_limit_error", "budget_exceeded");
        Assert.NotNull(response.Headers.RetryAfter);
        Assert.Empty(secondary.Requests);
        Assert.Equal((BudgetGateway.Limit - estimate + 1, 0), await gateway.UsageAsync()); // the billed attempt stays counted

        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(429, row.StatusCode);
        Assert.Equal("budget_exceeded", row.ErrorCode);
        Assert.Equal("primary", row.Provider);
        Assert.Equal(1, row.Attempts);
        Assert.True(row.UsageEstimated);
        Assert.Equal(estimate, row.PromptTokens + row.CompletionTokens);
    }

    [Fact]
    public async Task Primary_400_is_returned_without_calling_the_secondary()
    {
        const string ErrorBody = """{"error":{"message":"bad","type":"invalid_request_error","code":"bad"}}""";
        var primary = new FakeProvider().RespondWith(HttpStatusCode.BadRequest, ErrorBody);
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await StartAsync(primary, secondary);

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(ErrorBody, await response.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal("primary", Header(response, "x-weir-provider"));
        Assert.Equal("1", Header(response, "x-weir-attempts"));
        Assert.Empty(secondary.Requests);
        Assert.Equal((0, 0), await gateway.UsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal("upstream_client_error", row.ErrorCode);
        Assert.False(row.FallbackUsed);
    }

    [Fact]
    public async Task Client_error_from_the_secondary_is_returned_with_fallback_used()
    {
        var primary = new FakeProvider().RespondWith(HttpStatusCode.ServiceUnavailable, "{}");
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.UnprocessableEntity, """{"error":{"message":"bad"}}""");
        await using var gateway = await StartAsync(primary, secondary);

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("secondary", Header(response, "x-weir-provider"));
        Assert.Equal("2", Header(response, "x-weir-attempts"));
        Assert.Equal((0, 0), await gateway.UsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.True(row.FallbackUsed);
        Assert.Equal(2, row.Attempts);
    }

    [Fact]
    public async Task Invalid_success_body_from_the_secondary_settles_the_estimate_once()
    {
        var primary = new FakeProvider().RespondWith(HttpStatusCode.InternalServerError, "{}");
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.OK, "<html>oops</html>");
        await using var gateway = await StartAsync(primary, secondary);
        var estimate = gateway.Estimate(RequestBody);

        using var response = await gateway.PostAsync();

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_invalid_response");
        Assert.Equal((estimate, 0), await gateway.UsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal("secondary", row.Provider);
        Assert.Equal(2, row.Attempts);
        Assert.True(row.UsageEstimated);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests, HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound, HttpStatusCode.BadGateway)]
    public async Task All_targets_failing_returns_502_upstream_unavailable_and_releases(
        HttpStatusCode primaryStatus, HttpStatusCode secondaryStatus)
    {
        var primary = new FakeProvider().RespondWith(primaryStatus, """{"error":"upstream secret detail"}""");
        var secondary = new FakeProvider().RespondWith(secondaryStatus, """{"error":"upstream secret detail"}""");
        await using var gateway = await StartAsync(primary, secondary);

        using var response = await gateway.PostAsync();

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_unavailable");
        Assert.DoesNotContain("secret", await response.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
        Assert.False(response.Headers.Contains("x-weir-provider")); // Weir's own error
        Assert.Equal((0, 0), await gateway.UsageAsync());

        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(502, row.StatusCode);
        Assert.Equal("upstream_unavailable", row.ErrorCode);
        Assert.Equal("secondary", row.Provider); // the last target tried
        Assert.Equal(2, row.Attempts);
        Assert.False(row.FallbackUsed); // no target answered
        Assert.False(row.UsageEstimated);
    }

    [Fact]
    public async Task All_targets_failing_after_sending_settles_one_estimate_per_billed_attempt()
    {
        // AC 15's exception: attempts that may have been billed are settled at the estimate, not released.
        var primary = new FakeProvider().Throw(new HttpRequestException("connection reset"));
        var secondary = new FakeProvider().Throw(new HttpRequestException("connection reset"));
        await using var gateway = await StartAsync(primary, secondary);
        var estimate = gateway.Estimate(RequestBody);

        using var response = await gateway.PostAsync();

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_unavailable");
        Assert.Equal((2 * estimate, 0), await gateway.UsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(2, row.Attempts);
        Assert.True(row.UsageEstimated);
        Assert.Equal(2 * estimate, row.PromptTokens + row.CompletionTokens);
        Assert.Null(row.CostUsd); // the secondary's model has no price, so the total is unknown
    }

    [Fact]
    public async Task Billed_attempt_then_failure_status_settles_only_the_billed_attempt()
    {
        var primary = new FakeProvider().Throw(new HttpRequestException("connection reset"));
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.ServiceUnavailable, "{}");
        await using var gateway = await StartAsync(primary, secondary);
        var estimate = gateway.Estimate(RequestBody);

        using var response = await gateway.PostAsync();

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_unavailable");
        Assert.Equal((estimate, 0), await gateway.UsageAsync()); // second reservation released, first billed
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.True(row.UsageEstimated);
        Assert.Equal(estimate, row.PromptTokens + row.CompletionTokens);
    }

    private static string Header(HttpResponseMessage response, string name) => Assert.Single(response.Headers.GetValues(name));

    private Task<BudgetGateway> StartAsync(
        FakeProvider primary, FakeProvider secondary, Dictionary<string, string?>? settings = null) =>
        BudgetGateway.StartAsync(postgres, primary, settings: settings, secondary: secondary);
}
