using System.Diagnostics;
using System.Net;
using System.Text;
using Weir.Gateway.Auth;
using Weir.Gateway.Usage;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>
/// <c>x-weir-request-id</c> (SPEC §5.1): every <c>/v1/*</c> response carries the request's W3C trace id, errors
/// included, and the request's <c>request_log</c> row stores the same id (SPEC §5.6).
/// </summary>
public sealed class RequestIdTests(PostgresFixture postgres)
{
    private const string CompletionBody = """
        {"id":"chatcmpl-1","object":"chat.completion","choices":[],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}
        """;

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    private const string TraceId = "4bf92f3577b34da6a3ce929d0e0e4736";

    [Fact]
    public async Task Request_id_is_the_trace_id_of_the_incoming_traceparent_and_is_logged()
    {
        await using var gateway = await BudgetGateway.StartAsync(postgres, new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody));

        using var response = await gateway.SendAsync(ChatRequest());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(TraceId, RequestIdOf(response));
        Assert.Equal(TraceId, Assert.Single(await gateway.LogRowsAsync()).TraceId);
    }

    [Fact]
    public async Task Request_id_is_the_trace_id_of_the_request_span_without_a_traceparent()
    {
        var spans = new LockedCollection<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Microsoft.AspNetCore",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            // Recorded at start: the trace id is set then, while the span stops only after the client has its response.
            ActivityStarted = activity => spans.Add(activity.TraceId.ToHexString()),
        };
        ActivitySource.AddActivityListener(listener);
        await using var gateway = await BudgetGateway.StartAsync(postgres, new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody));

        using var first = await gateway.PostAsync();
        using var second = await gateway.PostAsync();

        var ids = new[] { RequestIdOf(first), RequestIdOf(second) };
        Assert.All(ids, id => Assert.Matches("^[0-9a-f]{32}$", id));
        Assert.NotEqual(ids[0], ids[1]);
        Assert.All(ids, id => Assert.Contains(id, spans.Snapshot()));
        Assert.Equal(ids, (await gateway.LogRowsAsync()).OrderBy(row => row.Id).Select(row => row.TraceId));
    }

    [Fact]
    public async Task Rejected_chat_completion_carries_the_request_id_in_its_response_and_its_plain_log_row()
    {
        await using var gateway = await BudgetGateway.StartAsync(postgres, new FakeProvider());

        using var response = await gateway.SendAsync(ChatRequest("""{"model":"fast"}"""));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(TraceId, RequestIdOf(response));
        Assert.Equal(TraceId, Assert.Single(await gateway.LogRowsAsync()).TraceId);
    }

    [Fact]
    public async Task Released_reservation_logs_the_request_id()
    {
        // A provider 4xx means it billed nothing: the reservation is released, with the log row, in one statement.
        var primary = new FakeProvider().RespondWith(
            HttpStatusCode.BadRequest, """{"error":{"message":"bad","type":"invalid_request_error","code":"bad"}}""");
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary);

        using var response = await gateway.SendAsync(ChatRequest());

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(TraceId, RequestIdOf(response));
        Assert.Equal(TraceId, Assert.Single(await gateway.LogRowsAsync()).TraceId);
        Assert.Equal((0, 0), await gateway.UsageAsync());
    }

    [Fact]
    public async Task Responses_without_a_log_row_carry_the_request_id()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        var key = await TestTenants.CreateAsync(connectionString, "demo", ["fast"], CancellationToken, rpmLimit: 1);
        var settings = TestSettings.Gateway();
        settings["Weir:IpRateLimit:PermitsPerMinute"] = "3";
        await using var app = new WeirAppFactory(connectionString, settings);
        using var anonymous = app.CreateClient();
        using var client = AuthenticationTests.ClientWithKey(app, key);

        using var unauthorized = await anonymous.GetAsync("/v1/models", CancellationToken);
        using var models = await client.GetAsync("/v1/models", CancellationToken);
        using var tenantLimited = await client.GetAsync("/v1/models", CancellationToken);
        using var ipLimited = await client.GetAsync("/v1/nope", CancellationToken);

        Assert.Equal(
            [HttpStatusCode.Unauthorized, HttpStatusCode.OK, HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests],
            new[] { unauthorized, models, tenantLimited, ipLimited }.Select(r => r.StatusCode));
        var ids = new[] { unauthorized, models, tenantLimited, ipLimited }.Select(RequestIdOf).ToList();
        Assert.All(ids, id => Assert.Matches("^[0-9a-f]{32}$", id));
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [Fact]
    public async Task Unknown_v1_route_carries_the_request_id_and_health_probes_do_not()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        var key = await TestTenants.CreateAsync(connectionString, "demo", ["fast"], CancellationToken);
        await using var app = new WeirAppFactory(connectionString, TestSettings.Gateway());
        using var client = AuthenticationTests.ClientWithKey(app, key);

        using var notFound = await client.GetAsync("/v1/nope", CancellationToken);
        using var health = await client.GetAsync("/health/live", CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
        Assert.Matches("^[0-9a-f]{32}$", RequestIdOf(notFound));
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.False(health.Headers.Contains(RequestId.HeaderName));
    }

    [Fact]
    public async Task Unhandled_error_response_carries_the_request_id()
    {
        // The tenant cache reads the clock on every lookup, so a broken clock fails inside authentication and the
        // error handler writes the 500.
        await using var app = new WeirAppFactory(
            WeirAppFactory.UnreachableDatabase, TestSettings.Gateway(), timeProvider: new BrokenTimeProvider());
        using var client = AuthenticationTests.ClientWithKey(app, ApiKeys.Generate().Key);

        using var response = await client.GetAsync("/v1/models", CancellationToken);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Matches("^[0-9a-f]{32}$", RequestIdOf(response));
    }

    /// <summary>A chat completion request with a <c>traceparent</c> naming <see cref="TraceId"/>.</summary>
    private static HttpRequestMessage ChatRequest(string body = BudgetGateway.RequestBody)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("traceparent", $"00-{TraceId}-00f067aa0ba902b7-01");
        return request;
    }

    private static string RequestIdOf(HttpResponseMessage response) =>
        Assert.Single(response.Headers.GetValues(RequestId.HeaderName));

    private sealed class BrokenTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => throw new InvalidOperationException("Broken clock.");
    }
}
