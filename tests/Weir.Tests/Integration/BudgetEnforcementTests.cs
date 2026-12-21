using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Weir.Gateway.Budget;
using Weir.Gateway.Data;
using Weir.Gateway.Endpoints;
using Weir.Gateway.Usage;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>
/// The budget wired into <c>/v1/chat/completions</c>: acceptance criteria 5–7 (SPEC §7), the usage-log rows of
/// SPEC §5.6, the client-left rules of ADR-0002 and the settle-failure rule of SPEC §5.4.
/// </summary>
public sealed class BudgetEnforcementTests(PostgresFixture postgres)
{
    private const long Limit = 100_000;
    private const string RequestBody = """{"model":"fast","messages":[{"role":"user","content":"hi"}]}""";

    // 1,600 tokens billed: 1,000 in, 600 out (the 100 thinking tokens only show in total_tokens, as with Gemini).
    private const string CompletionBody = """
        {"id":"chatcmpl-1","object":"chat.completion","choices":[],"usage":{"prompt_tokens":1000,"completion_tokens":500,"total_tokens":1600}}
        """;

    private static readonly DateTimeOffset Now = new(2026, 12, 21, 23, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Today = new(2026, 12, 21);
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(5);

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Valid_request_settles_actual_usage_and_writes_one_log_row()
    {
        var primary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await StartAsync(primary);

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(CompletionBody, await response.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal("primary", Header(response, "x-weir-provider"));
        Assert.Equal("primary-fast-model", Header(response, "x-weir-model"));
        Assert.Equal("1", Header(response, "x-weir-attempts"));
        Assert.Equal((Limit - 1_600).ToString(CultureInfo.InvariantCulture), Header(response, "x-weir-budget-remaining"));
        Assert.Equal((1_600, 0), await gateway.UsageAsync());

        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(gateway.TenantId, row.TenantId);
        Assert.Equal("fast", row.Alias);
        Assert.Equal("primary", row.Provider);
        Assert.Equal("primary-fast-model", row.Model);
        Assert.Equal(200, row.StatusCode);
        Assert.Null(row.ErrorCode);
        Assert.Equal(1_000, row.PromptTokens);
        Assert.Equal(600, row.CompletionTokens);
        Assert.Equal(gateway.Estimate(RequestBody), row.EstimatedTokens);
        Assert.False(row.UsageEstimated);
        Assert.Equal(0.0022m, row.CostUsd); // (1000 × $1 + 600 × $2) / 1e6
        Assert.Equal(1, row.Attempts);
        Assert.False(row.FallbackUsed);
        Assert.Equal(Now, row.CreatedAt);
    }

    [Fact]
    public async Task Response_without_usage_settles_the_estimate()
    {
        var primary = new FakeProvider().RespondWith(HttpStatusCode.OK, """{"id":"chatcmpl-1","choices":[]}""");
        await using var gateway = await StartAsync(primary);
        var estimate = gateway.Estimate(RequestBody);

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal((estimate, 0), await gateway.UsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.True(row.UsageEstimated);
        Assert.Equal(estimate, row.PromptTokens + row.CompletionTokens);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("<html><body>502 Bad Gateway</body></html>")]
    [InlineData("""[{"usage":{"prompt_tokens":1,"completion_tokens":1}}]""")]
    [InlineData("""{"id":"chatcmpl-1","choices":[""")]
    [InlineData(" \n ")]
    [InlineData("")]
    public async Task Success_status_with_a_body_that_is_not_a_json_object_returns_502_upstream_invalid_response_and_settles_the_estimate(
        string body)
    {
        var primary = new FakeProvider().RespondWith(HttpStatusCode.OK, body);
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await StartAsync(primary, secondary: secondary);
        var estimate = gateway.Estimate(RequestBody);

        using var response = await gateway.PostAsync();

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_invalid_response");
        // Weir's own error, not a provider response: no x-weir-* headers (SPEC §5.1).
        Assert.DoesNotContain(response.Headers, header => header.Key.StartsWith("x-weir-", StringComparison.OrdinalIgnoreCase));
        Assert.Single(primary.Requests);
        Assert.Empty(secondary.Requests); // "fast" has a secondary, but the provider already did the work
        Assert.Equal((estimate, 0), await gateway.UsageAsync());

        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(502, row.StatusCode);
        Assert.Equal("upstream_invalid_response", row.ErrorCode);
        Assert.Equal("primary", row.Provider);
        Assert.True(row.UsageEstimated);
        Assert.Equal(estimate, row.PromptTokens + row.CompletionTokens);
        Assert.Equal(estimate, row.EstimatedTokens);
        Assert.Equal((row.PromptTokens!.Value * 1m + row.CompletionTokens!.Value * 2m) / 1_000_000m, row.CostUsd);
        Assert.Equal(1, row.Attempts);
    }

    [Fact]
    public async Task Response_with_a_duplicate_key_is_returned_and_settles_the_estimate()
    {
        // Still an answer, but which "usage" counts is ambiguous: neither does, the estimate is settled.
        const string Body = """{"id":"chatcmpl-1","choices":[],"usage":{"prompt_tokens":1,"completion_tokens":1},"usage":{"prompt_tokens":1,"completion_tokens":1}}""";
        var primary = new FakeProvider().RespondWith(HttpStatusCode.OK, Body);
        await using var gateway = await StartAsync(primary);
        var estimate = gateway.Estimate(RequestBody);

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Body, await response.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal((estimate, 0), await gateway.UsageAsync());
        Assert.True(Assert.Single(await gateway.LogRowsAsync()).UsageEstimated);
    }

    [Fact]
    public async Task Request_that_finishes_after_midnight_settles_on_the_day_it_reserved()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 23, 59, 59, 500, TimeSpan.Zero));
        var primary = new FakeProvider().RespondWith(_ =>
        {
            clock.Advance(TimeSpan.FromSeconds(1)); // the provider answers at 00:00:00.5 the next day
            return FakeProvider.Json(HttpStatusCode.OK, CompletionBody);
        });
        await using var gateway = await StartAsync(primary, clock: clock);
        await gateway.SeedUsageAsync(used: 10_000);
        await gateway.SeedUsageAsync(used: 123, day: Today.AddDays(1));
        using var settleFailures = new CounterRecorder(gateway.Services, WeirMetrics.MeterName, "weir.settle.failures");

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal((10_000 + 1_600, 0), await gateway.UsageAsync());
        Assert.Equal((123, 0), await gateway.UsageAsync(Today.AddDays(1))); // the new day's row is untouched
        // What is left of the day the request counted against, not of the new day.
        Assert.Equal((Limit - 10_000 - 1_600).ToString(CultureInfo.InvariantCulture), Header(response, "x-weir-budget-remaining"));
        Assert.Equal(200, Assert.Single(await gateway.LogRowsAsync()).StatusCode);
        Assert.Equal(0, settleFailures.Total);
    }

    [Fact]
    public async Task Request_that_fails_after_midnight_releases_on_the_day_it_reserved()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 23, 59, 59, 500, TimeSpan.Zero));
        var primary = new FakeProvider().RespondWith(_ =>
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            return FakeProvider.Json(HttpStatusCode.InternalServerError, """{"error":"boom"}""");
        });
        await using var gateway = await StartAsync(primary, clock: clock);
        await gateway.SeedUsageAsync(used: 10_000);

        using var response = await gateway.PostAsync();

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_unavailable");
        Assert.Equal((10_000, 0), await gateway.UsageAsync());
        Assert.Null(await gateway.FindUsageAsync(Today.AddDays(1)));
        Assert.Equal(502, Assert.Single(await gateway.LogRowsAsync()).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Parallel_burst_admits_exactly_the_requests_that_fit_the_budget(bool firstTrafficOfTheDay)
    {
        const int Fit = 5;
        const int Burst = 10 * Fit;
        var primary = new FakeProvider();
        await using var gateway = await StartAsync(primary, maxPoolSize: 20);
        using var settleFailures = new CounterRecorder(gateway.Services, WeirMetrics.MeterName, "weir.settle.failures");

        // The budget fits exactly Fit requests at the app's own estimate, and the provider bills exactly the estimate.
        var estimate = gateway.Estimate(RequestBody);
        await gateway.ExecuteAsync($"UPDATE tenants SET daily_token_limit = {Fit * estimate}");
        if (!firstTrafficOfTheDay)
        {
            await gateway.SeedUsageAsync(used: 0);
        }

        var completion = $$$"""{"choices":[],"usage":{"prompt_tokens":{{{estimate}}},"completion_tokens":0,"total_tokens":{{{estimate}}}}}""";
        primary.RespondWith(async (_, cancellationToken) =>
        {
            // Hold each admitted request a moment, so reservations overlap instead of settling one by one.
            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
            return FakeProvider.Json(HttpStatusCode.OK, completion);
        });

        using var go = new SemaphoreSlim(0);
        var requests = Enumerable.Range(0, Burst).Select(_ => Task.Run(async () =>
        {
            await go.WaitAsync(CancellationToken);
            return await gateway.PostAsync();
        })).ToArray();
        go.Release(Burst);
        var responses = await Task.WhenAll(requests);

        try
        {
            Assert.Equal(Fit, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
            foreach (var response in responses.Where(r => r.StatusCode != HttpStatusCode.OK))
            {
                await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.TooManyRequests, "rate_limit_error", "budget_exceeded");
            }
        }
        finally
        {
            foreach (var response in responses)
            {
                response.Dispose();
            }
        }

        Assert.Equal((Fit * estimate, 0), await gateway.UsageAsync());
        Assert.Equal(Fit, primary.Requests.Count);
        var rows = await gateway.LogRowsAsync();
        Assert.Equal(Burst, rows.Count);
        Assert.Equal(Fit, rows.Count(r => r.StatusCode == 200));
        Assert.Equal(0, settleFailures.Total);
    }

    [Fact]
    public async Task Exhausted_budget_returns_429_budget_exceeded_without_calling_the_provider()
    {
        var primary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await StartAsync(primary);
        await gateway.SeedUsageAsync(used: Limit - 10);

        using var response = await gateway.PostAsync();

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.TooManyRequests, "rate_limit_error", "budget_exceeded");
        Assert.Equal(TimeSpan.FromHours(1), response.Headers.RetryAfter?.Delta); // until 00:00 UTC
        Assert.Empty(primary.Requests);
        Assert.Equal((Limit - 10, 0), await gateway.UsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(429, row.StatusCode);
        Assert.Equal("budget_exceeded", row.ErrorCode);
        Assert.Equal("fast", row.Alias);
        Assert.Null(row.Provider);
        Assert.Equal(gateway.Estimate(RequestBody), row.EstimatedTokens);
        Assert.Equal(0, row.Attempts);
    }

    [Fact]
    public async Task Estimate_over_the_daily_limit_returns_400_invalid_request()
    {
        const string Body = """{"model":"fast","messages":[{"role":"user","content":"hi"}],"max_tokens":1000}""";
        var primary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await StartAsync(primary, dailyLimit: 500);

        using var response = await gateway.PostAsync(Body);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadRequest, "invalid_request_error", "invalid_request");
        Assert.Empty(primary.Requests);
        Assert.Null(await gateway.FindUsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(400, row.StatusCode);
        Assert.Equal("invalid_request", row.ErrorCode);
        Assert.Equal(gateway.Estimate(Body), row.EstimatedTokens);
    }

    [Fact]
    public async Task Client_that_left_during_the_reserve_gets_no_upstream_call_and_its_reservation_is_released()
    {
        var primary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        var settings = Settings();
        // Far beyond WaitLimit: a reserve that timed out instead of committing can't produce the log row in time.
        settings["Weir:Budget:TimeoutSeconds"] = "30";
        await using var gateway = await StartAsync(primary, settings: settings);
        await gateway.SeedUsageAsync(used: 0);

        // Hold the budget row's lock: the reserve statement is sent, then waits for it inside PostgreSQL.
        await using var holder = await gateway.OpenConnectionAsync();
        await using var transaction = await holder.BeginTransactionAsync(CancellationToken);
        await using (var lockRow = new NpgsqlCommand("SELECT 1 FROM daily_usage WHERE tenant_id = $1 FOR UPDATE", holder, transaction))
        {
            lockRow.Parameters.Add(new NpgsqlParameter { Value = gateway.TenantId });
            await lockRow.ExecuteScalarAsync(CancellationToken);
        }

        using var client = new CancellationTokenSource();
        var sending = gateway.PostAsync(cancellationToken: client.Token);
        await gateway.WaitUntilAStatementWaitsForALockAsync();
        await client.CancelAsync(); // the client disconnects while the reserve is in PostgreSQL
        await transaction.RollbackAsync(CancellationToken); // now the reserve commits
        // Only now: the test server completes the client's call once the handler has finished.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending);

        var row = await gateway.WaitForLogRowAsync();
        Assert.Equal(ChatCompletionHandler.ClientClosedRequest, row.StatusCode);
        Assert.Equal(ChatCompletionHandler.ClientDisconnected, row.ErrorCode);
        Assert.Null(row.Provider); // released before the attempt, not after a cancelled one
        Assert.Equal(0, row.Attempts);
        Assert.Empty(primary.Requests);
        Assert.Equal((0, 0), await gateway.UsageAsync());
    }

    [Fact]
    public async Task Client_that_leaves_during_the_upstream_call_releases_the_reservation()
    {
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var primary = new FakeProvider().RespondWith(async (_, token) =>
        {
            called.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new UnreachableException();
        });
        await using var gateway = await StartAsync(primary);

        using var client = new CancellationTokenSource();
        var sending = gateway.PostAsync(cancellationToken: client.Token);
        await called.Task.WaitAsync(WaitLimit, CancellationToken);
        await client.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending);

        var row = await gateway.WaitForLogRowAsync();
        Assert.Equal(ChatCompletionHandler.ClientClosedRequest, row.StatusCode);
        Assert.Equal(ChatCompletionHandler.ClientDisconnected, row.ErrorCode);
        Assert.Equal("primary", row.Provider);
        Assert.Equal(1, row.Attempts);
        Assert.Equal((0, 0), await gateway.UsageAsync());
    }

    [Fact]
    public async Task Provider_client_error_releases_the_reservation_and_is_logged()
    {
        var primary = new FakeProvider().RespondWith(
            HttpStatusCode.BadRequest, """{"error":{"message":"bad","type":"invalid_request_error","code":"context_length_exceeded"}}""");
        await using var gateway = await StartAsync(primary);

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(response.Headers.Contains("x-weir-budget-remaining"));
        Assert.Equal((0, 0), await gateway.UsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(400, row.StatusCode);
        Assert.Equal(ChatCompletionHandler.UpstreamClientError, row.ErrorCode); // never the provider's code
        Assert.Equal("primary", row.Provider);
        Assert.Null(row.PromptTokens);
        Assert.Null(row.CostUsd);
    }

    [Fact]
    public async Task Upstream_failure_releases_the_reservation_and_logs_upstream_unavailable()
    {
        var primary = new FakeProvider().RespondWith(HttpStatusCode.InternalServerError, """{"error":"boom"}""");
        await using var gateway = await StartAsync(primary);

        using var response = await gateway.PostAsync();

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_unavailable");
        Assert.Equal((0, 0), await gateway.UsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(502, row.StatusCode);
        Assert.Equal("upstream_unavailable", row.ErrorCode);
    }

    [Fact]
    public async Task Unexpected_error_after_the_reserve_releases_the_reservation_and_returns_500()
    {
        var primary = new FakeProvider().Throw(new InvalidOperationException("a bug, not an upstream failure"));
        await using var gateway = await StartAsync(primary);

        using var response = await gateway.PostAsync();

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.InternalServerError, "api_error", "internal_error");
        Assert.Equal((0, 0), await gateway.UsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(500, row.StatusCode);
        Assert.Equal("internal_error", row.ErrorCode);
        Assert.Equal("primary", row.Provider);
    }

    [Fact]
    public async Task Database_failure_during_the_reserve_returns_503_without_an_upstream_call()
    {
        var primary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await StartAsync(primary);
        await gateway.ExecuteAsync("ALTER TABLE daily_usage RENAME TO daily_usage_gone");

        using var response = await gateway.PostAsync();

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.ServiceUnavailable, "api_error", "service_unavailable");
        Assert.Empty(primary.Requests);
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(503, row.StatusCode);
        Assert.Equal("service_unavailable", row.ErrorCode);
    }

    [Fact]
    public async Task Settle_failure_still_returns_the_response_and_counts_weir_settle_failures()
    {
        var primary = new FakeProvider();
        await using var gateway = await StartAsync(primary);
        primary.RespondWith(async (_, token) =>
        {
            // The provider answers, but the settle statement can't write its log row, so it rolls back.
            await gateway.ExecuteAsync("ALTER TABLE request_log RENAME TO request_log_gone");
            return FakeProvider.Json(HttpStatusCode.OK, CompletionBody);
        });
        using var settleFailures = new CounterRecorder(gateway.Services, WeirMetrics.MeterName, "weir.settle.failures");

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(CompletionBody, await response.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal("primary", Header(response, "x-weir-provider"));
        Assert.False(response.Headers.Contains("x-weir-budget-remaining"));
        Assert.Equal(1, settleFailures.Total);
        Assert.Equal((0, gateway.Estimate(RequestBody)), await gateway.UsageAsync()); // the reservation stays in place
    }

    [Fact]
    public async Task Release_failure_keeps_the_answer_and_counts_weir_settle_failures()
    {
        const string ErrorBody = """{"error":{"message":"bad","type":"invalid_request_error","code":"bad"}}""";
        var primary = new FakeProvider();
        await using var gateway = await StartAsync(primary);
        primary.RespondWith(async (_, token) =>
        {
            await gateway.ExecuteAsync("ALTER TABLE request_log RENAME TO request_log_gone");
            return FakeProvider.Json(HttpStatusCode.BadRequest, ErrorBody);
        });
        using var settleFailures = new CounterRecorder(gateway.Services, WeirMetrics.MeterName, "weir.settle.failures");

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(ErrorBody, await response.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal(1, settleFailures.Total);
        Assert.Equal((0, gateway.Estimate(RequestBody)), await gateway.UsageAsync());
    }

    [Fact]
    public async Task Successful_settle_counts_no_failure()
    {
        var primary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await StartAsync(primary);
        using var settleFailures = new CounterRecorder(gateway.Services, WeirMetrics.MeterName, "weir.settle.failures");

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, settleFailures.Total);
    }

    [Theory]
    [InlineData("""{"model":"nope","messages":[{"role":"user","content":"hi"}]}""", 404, "model_not_found", null)]
    [InlineData("""{"model":"smart","messages":[{"role":"user","content":"hi"}]}""", 403, "model_not_allowed", "smart")]
    [InlineData("{not json", 400, "invalid_request", null)]
    [InlineData("""{"model":"fast","messages":[{"role":"user","content":"hi"}],"stream":true}""", 400, "stream_not_supported", null)]
    [InlineData("""{"model":"fast","messages":[{"role":"user","content":"hi"}],"max_tokens":0}""", 400, "invalid_request", null)]
    [InlineData("TOO_LARGE", 413, "payload_too_large", null)]
    public async Task Request_rejected_before_a_reservation_gets_one_log_row(
        string body, int status, string errorCode, string? alias)
    {
        var primary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        var settings = Settings();
        settings["Weir:MaxRequestBodyBytes"] = "2000";
        await using var gateway = await StartAsync(primary, settings: settings);

        using var response = await gateway.PostAsync(body == "TOO_LARGE" ? $$"""{"pad":"{{new string('x', 3_000)}}"}""" : body);

        Assert.Equal(status, (int)response.StatusCode);
        Assert.Empty(primary.Requests);
        Assert.Null(await gateway.FindUsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(status, row.StatusCode);
        Assert.Equal(errorCode, row.ErrorCode);
        Assert.Equal(alias, row.Alias);
        Assert.Null(row.Provider);
        Assert.Null(row.Model);
        Assert.Null(row.EstimatedTokens);
        Assert.Equal(0, row.Attempts);
        Assert.Equal(Now, row.CreatedAt);
    }

    private static string Header(HttpResponseMessage response, string name) => Assert.Single(response.Headers.GetValues(name));

    /// <summary>The shared test routes, with a price for the primary's <c>fast</c> model.</summary>
    private static Dictionary<string, string?> Settings()
    {
        var settings = TestSettings.Gateway();
        settings["Weir:Pricing:0:Provider"] = "primary";
        settings["Weir:Pricing:0:Model"] = "primary-fast-model";
        settings["Weir:Pricing:0:InputPer1M"] = "1";
        settings["Weir:Pricing:0:OutputPer1M"] = "2";
        return settings;
    }

    private async Task<Gateway> StartAsync(
        FakeProvider primary,
        long dailyLimit = Limit,
        Dictionary<string, string?>? settings = null,
        FakeProvider? secondary = null,
        FakeTimeProvider? clock = null,
        int? maxPoolSize = null)
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        // The test databases are unpooled (PostgresFixture). A burst test pools the gateway's own connections instead,
        // so it holds at most maxPoolSize connections however many requests it fires: it must fail on budget logic,
        // never on PostgreSQL's max_connections.
        var appConnectionString = maxPoolSize is { } size
            ? new NpgsqlConnectionStringBuilder(connectionString) { Pooling = true, MaxPoolSize = size }.ConnectionString
            : connectionString;
        var key = await TestTenants.CreateAsync(
            connectionString, "demo", ["fast", "writer"], CancellationToken, dailyTokenLimit: dailyLimit);
        Guid tenantId;
        await using (var db = PostgresFixture.CreateDbContext(connectionString))
        {
            tenantId = await db.Tenants.Where(t => t.Name == "demo").Select(t => t.Id).SingleAsync(CancellationToken);
        }

        var app = new WeirAppFactory(
            appConnectionString,
            settings ?? Settings(),
            clock ?? new FakeTimeProvider(Now),
            new Dictionary<string, FakeProvider> { ["primary"] = primary, ["secondary"] = secondary ?? new FakeProvider() });
        return new Gateway(
            app, AuthenticationTests.ClientWithKey(app, key), connectionString, tenantId,
            pooledConnectionString: maxPoolSize is null ? null : appConnectionString);
    }

    private sealed class Gateway(
        WeirAppFactory app, HttpClient client, string connectionString, Guid tenantId, string? pooledConnectionString = null)
        : IAsyncDisposable
    {
        public Guid TenantId => tenantId;

        public IServiceProvider Services => app.Services;

        public Task<HttpResponseMessage> PostAsync(string body = RequestBody, CancellationToken? cancellationToken = null) =>
            client.PostAsync(
                "/v1/chat/completions",
                new StringContent(body, Encoding.UTF8, "application/json"),
                cancellationToken ?? CancellationToken);

        /// <summary>The app's own estimate for <paramref name="body"/>.</summary>
        public long Estimate(string body) =>
            app.Services.GetRequiredService<TokenEstimator>().Estimate(JsonNode.Parse(body)!.AsObject()).Total;

        public async Task SeedUsageAsync(long used, DateOnly? day = null)
        {
            await using var db = PostgresFixture.CreateDbContext(connectionString);
            db.DailyUsage.Add(new DailyUsage { TenantId = tenantId, Day = day ?? Today, UsedTokens = used, ReservedTokens = 0 });
            await db.SaveChangesAsync(CancellationToken);
        }

        public async Task<(long Used, long Reserved)> UsageAsync(DateOnly? day = null) =>
            await FindUsageAsync(day) ?? throw new InvalidOperationException($"No usage row for {day ?? Today}.");

        public async Task<(long Used, long Reserved)?> FindUsageAsync(DateOnly? day = null)
        {
            var on = day ?? Today;
            await using var db = PostgresFixture.CreateDbContext(connectionString);
            var row = await db.DailyUsage.AsNoTracking()
                .SingleOrDefaultAsync(u => u.TenantId == tenantId && u.Day == on, CancellationToken);
            return row is null ? null : (row.UsedTokens, row.ReservedTokens);
        }

        public async Task<List<RequestLog>> LogRowsAsync()
        {
            await using var db = PostgresFixture.CreateDbContext(connectionString);
            return await db.RequestLog.AsNoTracking().ToListAsync(CancellationToken);
        }

        /// <summary>For requests whose client left: the server finishes on its own after the client gave up.</summary>
        public async Task<RequestLog> WaitForLogRowAsync()
        {
            var deadline = Stopwatch.StartNew();
            while (true)
            {
                var rows = await LogRowsAsync();
                if (rows.Count > 0 || deadline.Elapsed > WaitLimit)
                {
                    return Assert.Single(rows);
                }

                await Task.Delay(50, CancellationToken);
            }
        }

        public async Task WaitUntilAStatementWaitsForALockAsync()
        {
            await using var connection = await OpenConnectionAsync();
            await using var waiting = new NpgsqlCommand(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'",
                connection);
            var deadline = Stopwatch.StartNew();
            while ((long)(await waiting.ExecuteScalarAsync(CancellationToken))! == 0)
            {
                Assert.True(deadline.Elapsed < WaitLimit, "No statement started waiting for the lock.");
                await Task.Delay(20, CancellationToken);
            }
        }

        public async Task ExecuteAsync(string sql)
        {
            await using var connection = await OpenConnectionAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync(CancellationToken);
        }

        public async Task<NpgsqlConnection> OpenConnectionAsync()
        {
            var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(CancellationToken);
            return connection;
        }

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.DisposeAsync();
            if (pooledConnectionString is not null)
            {
                // Idle pooled connections would otherwise stay open after the test.
                await using var connection = new NpgsqlConnection(pooledConnectionString);
                NpgsqlConnection.ClearPool(connection);
            }
        }
    }
}
