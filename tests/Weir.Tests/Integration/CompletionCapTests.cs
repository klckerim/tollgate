using System.Net;
using System.Text.Json.Nodes;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>A request without a completion limit gets the alias's cap, upstream and in the reservation (ADR-0008, SPEC §5.1).</summary>
public sealed class CompletionCapTests(PostgresFixture postgres)
{
    private const long DefaultCap = 4096;

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("")]
    [InlineData(""","max_tokens":null,"max_completion_tokens":null""")]
    public async Task Request_without_a_limit_cannot_push_the_day_over_its_limit(string limits)
    {
        // The day fits one request. The provider answers like a real one: as long as it likes, up to the limit it was sent.
        const long DailyLimit = 5_000;
        var primary = new FakeProvider().RespondWith(request => TalkativeAnswer(request.Body, wanted: 20_000));
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary, DailyLimit);

        using var response = await gateway.PostAsync(Body("fast", limits));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var (used, reserved) = await gateway.UsageAsync();
        Assert.True(used <= DailyLimit, $"used {used} of {DailyLimit}");
        Assert.Equal(0, reserved);
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(DefaultCap, row.CompletionTokens);
        Assert.True(used <= row.EstimatedTokens, $"used {used}, reserved {row.EstimatedTokens}");
    }

    [Theory]
    [InlineData("")]
    [InlineData(""","max_tokens":null""")]
    [InlineData(""","max_tokens":null,"max_completion_tokens":null""")]
    public async Task Every_target_gets_the_cap_when_the_client_sends_no_limit(string limits)
    {
        var primary = new FakeProvider().RespondWith(HttpStatusCode.InternalServerError, "{}");
        var secondary = new FakeProvider().RespondWith(request => TalkativeAnswer(request.Body, wanted: 10));
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary, secondary: secondary);

        using var response = await gateway.PostAsync(Body("fast", limits));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        foreach (var request in new[] { Assert.Single(primary.Requests), Assert.Single(secondary.Requests) })
        {
            var sent = JsonNode.Parse(request.Body)!.AsObject();
            Assert.Equal(DefaultCap, (long)sent["max_completion_tokens"]!);
            // Gemini answers 400 when it gets both fields.
            Assert.False(sent.ContainsKey("max_tokens"), request.Body);
        }
    }

    [Theory]
    [InlineData("max_tokens", 50)]
    [InlineData("max_completion_tokens", 50)]
    [InlineData("max_tokens", 9_000)] // above the cap: still the client's decision
    [InlineData("max_completion_tokens", 9_000)]
    public async Task Limit_from_the_client_goes_upstream_unchanged_and_is_reserved(string field, long limit)
    {
        var body = Body("fast", $",\"{field}\":{limit}");
        var primary = new FakeProvider().RespondWith(request => TalkativeAnswer(request.Body, wanted: 10));
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary);

        using var response = await gateway.PostAsync(body);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var expected = JsonNode.Parse(body)!.AsObject();
        expected["model"] = "primary-fast-model";
        var sent = Assert.Single(primary.Requests).Body;
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(sent)), sent);
        var estimated = Assert.Single(await gateway.LogRowsAsync()).EstimatedTokens;
        Assert.InRange(estimated!.Value, limit + 1, limit + 200);
    }

    [Fact]
    public async Task Cap_is_reserved_for_each_of_n_answers()
    {
        var primary = new FakeProvider().RespondWith(request => TalkativeAnswer(request.Body, wanted: 10));
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary);

        using var response = await gateway.PostAsync(Body("fast", ",\"n\":3"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(DefaultCap, (long)JsonNode.Parse(Assert.Single(primary.Requests).Body)!["max_completion_tokens"]!);
        Assert.InRange(Assert.Single(await gateway.LogRowsAsync()).EstimatedTokens!.Value, 3 * DefaultCap + 1, 3 * DefaultCap + 200);
    }

    [Fact]
    public async Task An_alias_can_have_its_own_cap()
    {
        var settings = BudgetGateway.Settings();
        settings["Weir:CompletionCaps:Default"] = "300";
        settings["Weir:CompletionCaps:Aliases:writer"] = "700";
        var primary = new FakeProvider().RespondWith(request => TalkativeAnswer(request.Body, wanted: 10));
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary, settings: settings);

        using var fast = await gateway.PostAsync(Body("fast"));
        using var writer = await gateway.PostAsync(Body("writer"));

        Assert.Equal([300, 700], primary.Requests.Select(request => (long)JsonNode.Parse(request.Body)!["max_completion_tokens"]!));
    }

    private static string Body(string alias, string limits = "") =>
        $$"""{"model":"{{alias}}","messages":[{"role":"user","content":"hi"}]{{limits}}}""";

    /// <summary>Usage of a provider that wants to write <paramref name="wanted"/> tokens and stops at the limit in the request.</summary>
    private static HttpResponseMessage TalkativeAnswer(string requestBody, long wanted)
    {
        var request = JsonNode.Parse(requestBody)!;
        var limit = (long?)request["max_completion_tokens"] ?? (long?)request["max_tokens"] ?? long.MaxValue;
        return FakeProvider.Json(
            HttpStatusCode.OK,
            $$$"""{"id":"chatcmpl-1","choices":[],"usage":{"prompt_tokens":73,"completion_tokens":{{{Math.Min(wanted, limit)}}}}}""");
    }
}
