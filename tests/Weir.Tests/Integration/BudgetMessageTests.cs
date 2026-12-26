using System.Net;
using System.Text.Json.Nodes;
using Npgsql;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>A refusal by the budget says what the request needs, what is left and what to do (ADR-0008, SPEC §5.1).</summary>
public sealed class BudgetMessageTests(PostgresFixture postgres)
{
    // "hi" reserves 110 prompt tokens: 100 + 8 + 2.
    private const string Uncapped = """{"model":"fast","messages":[{"role":"user","content":"hi"}]}""";

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Refused_reservation_says_what_it_needs_and_what_is_left()
    {
        await using var gateway = await StartAsync(dailyLimit: 50_000);
        await gateway.SeedUsageAsync(48_958);

        using var response = await gateway.PostAsync(Uncapped);

        await AssertErrorAsync(
            response, HttpStatusCode.TooManyRequests, "budget_exceeded",
            "This request needs up to 4,206 tokens (110 prompt + 4,096 completion) and 1,042 of today's 50,000 are left. "
            + "Send a smaller max_completion_tokens, or try again after 00:00 UTC.");
        Assert.NotNull(response.Headers.RetryAfter);
    }

    [Fact]
    public async Task Tokens_held_by_other_requests_are_not_left()
    {
        await using var gateway = await StartAsync(dailyLimit: 5_000);
        await gateway.SeedUsageAsync(1_000);
        await gateway.ExecuteAsync("UPDATE daily_usage SET reserved_tokens = 500");

        using var response = await gateway.PostAsync(Uncapped);

        Assert.Contains("and 3,500 of today's 5,000 are left", await MessageAsync(response), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(4_890)] // 110 left: exactly the prompt
    [InlineData(5_000)]
    [InlineData(6_000)] // a day that went over its limit has 0 left, not a negative number
    public async Task A_smaller_limit_is_not_suggested_when_the_prompt_alone_does_not_fit(long used)
    {
        await using var gateway = await StartAsync(dailyLimit: 5_000);
        await gateway.SeedUsageAsync(used);

        using var response = await gateway.PostAsync(Uncapped);

        await AssertErrorAsync(
            response, HttpStatusCode.TooManyRequests, "budget_exceeded",
            $"This request needs up to 4,206 tokens (110 prompt + 4,096 completion) and {Math.Max(0, 5_000 - used)} of today's "
            + "5,000 are left. Try again after 00:00 UTC.");
    }

    [Fact]
    public async Task Request_larger_than_the_whole_day_says_what_it_needs()
    {
        await using var gateway = await StartAsync(dailyLimit: 1_500);

        using var response = await gateway.PostAsync(Uncapped);

        await AssertErrorAsync(
            response, HttpStatusCode.BadRequest, "invalid_request",
            "This request needs up to 4,206 tokens (110 prompt + 4,096 completion), more than the daily limit of 1,500. "
            + "Send a smaller max_completion_tokens.");
    }

    [Fact]
    public async Task Prompt_larger_than_the_whole_day_is_told_to_shorten_it()
    {
        await using var gateway = await StartAsync(dailyLimit: 100);

        using var response = await gateway.PostAsync(Uncapped);

        await AssertErrorAsync(
            response, HttpStatusCode.BadRequest, "invalid_request",
            "This request needs up to 4,206 tokens (110 prompt + 4,096 completion), more than the daily limit of 100. "
            + "Send a shorter prompt.");
    }

    [Fact]
    public async Task Refusal_after_a_billed_attempt_says_what_is_left_now()
    {
        // The primary's attempt was sent and may have been billed: 4,206 tokens are spent, 794 are left (ADR-0003).
        var primary = new FakeProvider().Throw(new HttpRequestException("reset", inner: null));
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary, dailyLimit: 5_000);

        using var response = await gateway.PostAsync(Uncapped);

        await AssertErrorAsync(
            response, HttpStatusCode.TooManyRequests, "budget_exceeded",
            "This request needs up to 4,206 tokens (110 prompt + 4,096 completion) and 794 of today's 5,000 are left. "
            + "Send a smaller max_completion_tokens, or try again after 00:00 UTC.");
    }

    [Theory]
    [InlineData("\"max_tokens\":4096", "max_tokens")]
    [InlineData("\"max_tokens\":4096,\"max_completion_tokens\":null", "max_tokens")]
    [InlineData("\"max_completion_tokens\":4096", "max_completion_tokens")]
    [InlineData("\"max_tokens\":9,\"max_completion_tokens\":4096", "max_completion_tokens")] // the one that counts
    public async Task Advice_names_the_limit_the_client_uses(string limit, string named)
    {
        // Told to send the other one, a client would send both, and Gemini refuses that.
        await using var gateway = await StartAsync(dailyLimit: 50_000);
        await gateway.SeedUsageAsync(48_958);

        using var response = await gateway.PostAsync(Uncapped.Replace("\"model\"", limit + ",\"model\"", StringComparison.Ordinal));

        Assert.EndsWith($"are left. Send a smaller {named}, or try again after 00:00 UTC.", await MessageAsync(response), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Refusal_stands_when_what_is_left_cannot_be_read()
    {
        var settings = BudgetGateway.Settings();
        settings["Weir:Budget:TimeoutSeconds"] = "2"; // the read gives up after it; the reserve waits only milliseconds
        await using var gateway = await BudgetGateway.StartAsync(postgres, new FakeProvider(), dailyLimit: 5_000, settings: settings);
        await gateway.SeedUsageAsync(0);

        // The reserve waits for the row's lock. Behind it queues a lock on the whole table, which PostgreSQL grants once the
        // reserve is done and before the read that follows it.
        await using var row = await gateway.OpenConnectionAsync();
        await using var rowLock = await row.BeginTransactionAsync(CancellationToken);
        await using (var useUp = new NpgsqlCommand("UPDATE daily_usage SET used_tokens = 5000", row, rowLock))
        {
            await useUp.ExecuteNonQueryAsync(CancellationToken);
        }

        var sending = gateway.PostAsync(Uncapped);
        await gateway.WaitUntilAStatementWaitsForALockAsync();
        await using var table = await gateway.OpenConnectionAsync();
        await using var tableLock = await table.BeginTransactionAsync(CancellationToken);
        await using var lockTable = new NpgsqlCommand("LOCK TABLE daily_usage IN ACCESS EXCLUSIVE MODE", table, tableLock);
        var locking = lockTable.ExecuteNonQueryAsync(CancellationToken);
        await gateway.WaitUntilAStatementWaitsForALockAsync(statements: 2);
        await rowLock.CommitAsync(CancellationToken);

        using var response = await sending;
        await locking;
        await tableLock.RollbackAsync(CancellationToken);

        await AssertErrorAsync(
            response, HttpStatusCode.TooManyRequests, "budget_exceeded",
            "This request needs up to 4,206 tokens (110 prompt + 4,096 completion), more than what was left of today's budget. "
            + "Send a smaller max_completion_tokens, or try again after 00:00 UTC.");
        Assert.NotNull(response.Headers.RetryAfter);
        Assert.Equal(429, Assert.Single(await gateway.LogRowsAsync()).StatusCode);
    }

    private Task<BudgetGateway> StartAsync(long dailyLimit) =>
        BudgetGateway.StartAsync(postgres, new FakeProvider(), dailyLimit);

    private static async Task AssertErrorAsync(HttpResponseMessage response, HttpStatusCode status, string code, string message)
    {
        Assert.Equal(message, await MessageAsync(response));
        Assert.Equal(status, response.StatusCode);
        var error = JsonNode.Parse(await response.Content.ReadAsStringAsync(CancellationToken))!["error"]!;
        Assert.Equal(code, (string?)error["code"]);
    }

    private static async Task<string?> MessageAsync(HttpResponseMessage response) =>
        (string?)JsonNode.Parse(await response.Content.ReadAsStringAsync(CancellationToken))!["error"]!["message"];
}
