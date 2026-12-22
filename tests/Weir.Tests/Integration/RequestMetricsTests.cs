using System.Net;
using System.Net.Http.Headers;
using Weir.Gateway.Auth;
using Weir.Gateway.Usage;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>
/// <c>weir.requests</c> (SPEC §5.7): every <c>/v1/*</c> request is counted exactly once, with the tenant, the alias
/// and the outcome, including the requests that get no log row (401, rate limited, <c>/v1/models</c>).
/// </summary>
public sealed class RequestMetricsTests(PostgresFixture postgres)
{
    private const string Instrument = "weir.requests";
    private const string CompletionBody = """
        {"id":"chatcmpl-1","object":"chat.completion","choices":[],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}
        """;

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Successful_chat_completion_is_counted_as_ok_with_tenant_and_alias()
    {
        await using var gateway = await BudgetGateway.StartAsync(postgres, new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody));
        using var requests = new MetricRecorder(gateway.Services, WeirMetrics.MeterName, Instrument);

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var measurement = Assert.Single(requests.Measurements);
        Assert.Equal(1, measurement.Value);
        Assert.Equal("demo", measurement.Tag("weir.tenant"));
        Assert.Equal("fast", measurement.Tag("weir.alias"));
        Assert.Equal("ok", measurement.Tag("weir.outcome"));
    }

    [Fact]
    public async Task Rejected_chat_completion_is_counted_with_its_log_error_code()
    {
        await using var gateway = await BudgetGateway.StartAsync(postgres, new FakeProvider());
        await gateway.SeedUsageAsync(BudgetGateway.Limit);
        using var requests = new MetricRecorder(gateway.Services, WeirMetrics.MeterName, Instrument);

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        var measurement = Assert.Single(requests.Measurements);
        Assert.Equal("budget_exceeded", measurement.Tag("weir.outcome"));
        Assert.Equal("fast", measurement.Tag("weir.alias"));
        Assert.Equal("budget_exceeded", Assert.Single(await gateway.LogRowsAsync()).ErrorCode);
    }

    [Fact]
    public async Task Models_request_is_counted_with_tenant_and_no_alias()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        var key = await TestTenants.CreateAsync(connectionString, "demo", ["fast"], CancellationToken);
        await using var app = new WeirAppFactory(connectionString, TestSettings.Gateway());
        using var client = AuthenticationTests.ClientWithKey(app, key);
        using var requests = new MetricRecorder(app.Services, WeirMetrics.MeterName, Instrument);

        using var response = await client.GetAsync("/v1/models", CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var measurement = Assert.Single(requests.Measurements);
        Assert.Equal("demo", measurement.Tag("weir.tenant"));
        Assert.Null(measurement.Tag("weir.alias"));
        Assert.Equal("ok", measurement.Tag("weir.outcome"));
    }

    [Fact]
    public async Task Unauthenticated_request_is_counted_without_a_tenant()
    {
        await using var app = new WeirAppFactory(WeirAppFactory.UnreachableDatabase, TestSettings.Gateway());
        using var client = app.CreateClient();
        using var requests = new MetricRecorder(app.Services, WeirMetrics.MeterName, Instrument);

        using var response = await client.GetAsync("/v1/models", CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var measurement = Assert.Single(requests.Measurements);
        Assert.Null(measurement.Tag("weir.tenant"));
        Assert.Equal("invalid_api_key", measurement.Tag("weir.outcome"));
    }

    [Fact]
    public async Task Tenant_rate_limit_and_ip_rate_limit_have_their_own_outcomes()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        var key = await TestTenants.CreateAsync(connectionString, "demo", ["fast"], CancellationToken, rpmLimit: 1);
        var settings = TestSettings.Gateway();
        settings["Weir:IpRateLimit:PermitsPerMinute"] = "2";
        await using var app = new WeirAppFactory(connectionString, settings);
        using var client = AuthenticationTests.ClientWithKey(app, key);
        using var requests = new MetricRecorder(app.Services, WeirMetrics.MeterName, Instrument);

        using var admitted = await client.GetAsync("/v1/models", CancellationToken);
        using var tenantLimited = await client.GetAsync("/v1/models", CancellationToken);
        using var ipLimited = await client.GetAsync("/v1/models", CancellationToken);

        Assert.Equal(HttpStatusCode.OK, admitted.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, tenantLimited.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, ipLimited.StatusCode);
        Assert.Equal(
            ["ok", "rate_limited", "ip_rate_limited"],
            requests.Measurements.Select(m => m.Tag("weir.outcome")));
        // The per-IP limiter runs before authentication: there is no tenant to name yet.
        Assert.Equal(["demo", "demo", null], requests.Measurements.Select(m => m.Tag("weir.tenant")));
    }

    [Fact]
    public async Task Unknown_v1_route_is_counted_as_not_found()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        var key = await TestTenants.CreateAsync(connectionString, "demo", ["fast"], CancellationToken);
        await using var app = new WeirAppFactory(connectionString, TestSettings.Gateway());
        using var client = AuthenticationTests.ClientWithKey(app, key);
        using var requests = new MetricRecorder(app.Services, WeirMetrics.MeterName, Instrument);

        using var response = await client.GetAsync("/v1/nope", CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("not_found", Assert.Single(requests.Measurements).Tag("weir.outcome"));
    }

    [Fact]
    public async Task Unhandled_error_is_counted_as_internal_error()
    {
        await using var app = new WeirAppFactory(
            WeirAppFactory.UnreachableDatabase, TestSettings.Gateway(), timeProvider: new BrokenTimeProvider());
        using var client = AuthenticationTests.ClientWithKey(app, ApiKeys.Generate().Key);
        using var requests = new MetricRecorder(app.Services, WeirMetrics.MeterName, Instrument);

        using var response = await client.GetAsync("/v1/models", CancellationToken);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("internal_error", Assert.Single(requests.Measurements).Tag("weir.outcome"));
    }

    [Fact]
    public async Task Client_that_leaves_is_counted_as_client_disconnected()
    {
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var gateway = await BudgetGateway.StartAsync(postgres, new FakeProvider().Hang(called));
        using var requests = new MetricRecorder(gateway.Services, WeirMetrics.MeterName, Instrument);
        using var leave = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);

        var sending = gateway.PostAsync(cancellationToken: leave.Token);
        await called.Task.WaitAsync(BudgetGateway.WaitLimit, CancellationToken);
        await leave.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending);

        // The server finishes on its own after the client gave up.
        Assert.Equal("client_disconnected", (await gateway.WaitForLogRowAsync()).ErrorCode);
        var measurement = await WaitForSingleAsync(requests);
        Assert.Equal("client_disconnected", measurement.Tag("weir.outcome"));
        Assert.Equal("fast", measurement.Tag("weir.alias"));
    }

    [Fact]
    public async Task Health_requests_are_not_counted()
    {
        await using var app = new WeirAppFactory(WeirAppFactory.UnreachableDatabase, TestSettings.Gateway());
        using var client = app.CreateClient();
        using var requests = new MetricRecorder(app.Services, WeirMetrics.MeterName, Instrument);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiKeys.Generate().Key);

        using var live = await client.GetAsync("/health/live", CancellationToken);
        using var ready = await client.GetAsync("/health/ready", CancellationToken);

        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Empty(requests.Measurements);
    }

    private static async Task<Measurement> WaitForSingleAsync(MetricRecorder recorder)
    {
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (recorder.Measurements.Count == 0 && deadline.Elapsed < BudgetGateway.WaitLimit)
        {
            await Task.Delay(50, CancellationToken);
        }

        return Assert.Single(recorder.Measurements);
    }

    private sealed class BrokenTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => throw new InvalidOperationException("Broken clock.");
    }
}
