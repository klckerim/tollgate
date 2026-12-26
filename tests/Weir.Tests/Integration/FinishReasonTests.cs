using System.Net;
using Npgsql;
using Weir.Gateway.Usage;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>
/// Why an answer ended is logged and counted, so an operator sees a completion cap that is too small; a settlement above
/// its reservation is counted, so an estimate that is too low shows (ADR-0008, SPEC §5.6, §5.7).
/// </summary>
public sealed class FinishReasonTests(PostgresFixture postgres)
{
    private const string Uncapped = """{"model":"fast","messages":[{"role":"user","content":"hi"}]}""";
    private const string ClientLimit = """{"model":"fast","messages":[{"role":"user","content":"hi"}],"max_tokens":50}""";

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("""[{"finish_reason":"stop"}]""", "stop")]
    [InlineData("""[{"finish_reason":"length"}]""", "length")]
    [InlineData("""[{"finish_reason":"tool_calls"}]""", "tool_calls")]
    [InlineData("""[{"finish_reason":"content_filter"}]""", "content_filter")]
    [InlineData("""[{"finish_reason":"function_call"}]""", "function_call")]
    [InlineData("""[{"finish_reason":"stop"},{"finish_reason":"length"},{"finish_reason":"stop"}]""", "length")] // n > 1
    // A provider's own text never reaches the log or a tag (SPEC §5.6, §5.7).
    [InlineData("""[{"finish_reason":"the user asked for something"}]""", null)]
    [InlineData("""[{"finish_reason":null}]""", null)]
    [InlineData("""[{"finish_reason":{"length":1}},7]""", null)]
    [InlineData("[]", null)]
    [InlineData("\"none\"", null)]
    public async Task Finish_reason_is_logged_and_counted(string choices, string? expected)
    {
        await using var gateway = await BudgetGateway.StartAsync(postgres, Answer(choices, completion: 5));
        using var reasons = new MetricRecorder(gateway.Services, WeirMetrics.MeterName, "weir.finish_reasons");

        using var response = await gateway.PostAsync(Uncapped);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(expected, await LoggedFinishReasonAsync(gateway));
        var counted = Assert.Single(reasons.Measurements);
        Assert.Equal(expected ?? "unknown", counted.Tag("weir.finish_reason"));
        Assert.Equal("fast", counted.Tag("weir.alias"));
        Assert.Equal("primary", counted.Tag("weir.provider"));
        Assert.Equal("primary-fast-model", counted.Tag("weir.model"));
    }

    [Theory]
    [InlineData(Uncapped, "alias_cap")]
    [InlineData(ClientLimit, "client")]
    public async Task Counted_reason_tells_whose_limit_applied(string body, string limit)
    {
        await using var gateway = await BudgetGateway.StartAsync(postgres, Answer("""[{"finish_reason":"length"}]""", completion: 5));
        using var reasons = new MetricRecorder(gateway.Services, WeirMetrics.MeterName, "weir.finish_reasons");

        using var response = await gateway.PostAsync(body);

        Assert.Equal(limit, Assert.Single(reasons.Measurements).Tag("weir.completion_limit"));
    }

    [Fact]
    public async Task Request_without_an_answer_has_no_finish_reason()
    {
        var failing = new FakeProvider().RespondWith(HttpStatusCode.BadRequest, """{"error":{"message":"no"},"choices":[{"finish_reason":"stop"}]}""");
        await using var gateway = await BudgetGateway.StartAsync(postgres, failing);
        using var reasons = new MetricRecorder(gateway.Services, WeirMetrics.MeterName, "weir.finish_reasons");

        using var response = await gateway.PostAsync(Uncapped);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(await LoggedFinishReasonAsync(gateway));
        Assert.Empty(reasons.Measurements);
    }

    [Theory]
    // ClientLimit reserves 110 + 50.
    [InlineData(110, 50, null)]
    [InlineData(110, 10, null)]
    [InlineData(111, 50, "reservation")]
    [InlineData(20, 141, "reservation")] // a provider that ignored the completion limit
    [InlineData(111, 10, "prompt")] // the unused completion absorbed it: nothing overran yet, but the margin was too small
    public async Task Settlement_above_its_reservation_is_counted(long prompt, long completion, string? overrun)
    {
        await using var gateway = await BudgetGateway.StartAsync(postgres, Answer("[]", completion, prompt));
        using var counted = new MetricRecorder(gateway.Services, WeirMetrics.MeterName, "weir.budget.overruns");

        using var response = await gateway.PostAsync(ClientLimit);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(160, Assert.Single(await gateway.LogRowsAsync()).EstimatedTokens);
        // The provider's bill counts in full, whatever was reserved.
        Assert.Equal((prompt + completion, 0), await gateway.UsageAsync());
        Assert.Equal(overrun is null ? 0 : 1, counted.Measurements.Count);
        Assert.All(counted.Measurements, m =>
        {
            Assert.Equal(1, m.Value);
            Assert.Equal("primary", m.Tag("weir.provider"));
            Assert.Equal("primary-fast-model", m.Tag("weir.model"));
            Assert.Equal(overrun, m.Tag("weir.overrun"));
        });
    }

    private static FakeProvider Answer(string choices, long completion, long prompt = 3) => new FakeProvider().RespondWith(
        HttpStatusCode.OK,
        $$$"""{"id":"chatcmpl-1","choices":{{{choices}}},"usage":{"prompt_tokens":{{{prompt}}},"completion_tokens":{{{completion}}}}}""");

    private static async Task<string?> LoggedFinishReasonAsync(BudgetGateway gateway)
    {
        await using var connection = await gateway.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("SELECT finish_reason FROM request_log", connection);
        var value = await command.ExecuteScalarAsync(CancellationToken);
        return value is DBNull ? null : (string?)value;
    }
}
