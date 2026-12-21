using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>
/// Per-attempt timeout and overall deadline (SPEC §5.5) with the billing rules of ADR-0003: acceptance criteria 12
/// (timeout), 12b and 15 (timed-out targets). Small timeouts from configuration keep every test under a few seconds.
/// </summary>
public sealed class TimeoutTests(PostgresFixture postgres)
{
    private const string RequestBody = BudgetGateway.RequestBody;
    private const string CompletionBody = """
        {"id":"chatcmpl-3","object":"chat.completion","choices":[],"usage":{"prompt_tokens":1000,"completion_tokens":600,"total_tokens":1600}}
        """;

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Primary_timeout_after_the_body_was_sent_settles_its_estimate_and_the_secondary_serves()
    {
        // AC 12 (timeout) and AC 12b.
        var primary = new FakeProvider().Hang();
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await StartAsync(primary, secondary, attemptSeconds: 0.5);
        var estimate = gateway.Estimate(RequestBody);

        var elapsed = Stopwatch.StartNew();
        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.InRange(elapsed.Elapsed, TimeSpan.FromSeconds(0.5), BudgetGateway.WaitLimit);
        Assert.Equal("secondary", Header(response, "x-weir-provider"));
        Assert.Equal("2", Header(response, "x-weir-attempts"));
        Assert.Equal(1, primary.CancelledCalls); // the timed-out call was cancelled, not left running
        Assert.Equal((estimate + 1_600, 0), await gateway.UsageAsync());

        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(200, row.StatusCode);
        Assert.Equal(2, row.Attempts);
        Assert.True(row.FallbackUsed);
        Assert.True(row.UsageEstimated);
        Assert.Equal(estimate + 1_600, row.PromptTokens + row.CompletionTokens);
    }

    [Fact]
    public async Task Primary_timeout_whose_new_reservation_is_refused_returns_429_without_calling_the_secondary()
    {
        // AC 12b, second half.
        var primary = new FakeProvider().Hang();
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await StartAsync(primary, secondary, attemptSeconds: 0.5);
        var estimate = gateway.Estimate(RequestBody);
        await gateway.SeedUsageAsync(used: BudgetGateway.Limit - (2 * estimate) + 1);

        using var response = await gateway.PostAsync();

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.TooManyRequests, "rate_limit_error", "budget_exceeded");
        Assert.Empty(secondary.Requests);
        Assert.Equal((BudgetGateway.Limit - estimate + 1, 0), await gateway.UsageAsync()); // used grew by one estimate
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(1, row.Attempts);
        Assert.True(row.UsageEstimated);
    }

    [Fact]
    public async Task Primary_timeout_before_the_body_was_sent_releases_and_the_secondary_serves()
    {
        var primary = new FakeProvider().WithoutReadingBody().Hang();
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await StartAsync(primary, secondary, attemptSeconds: 0.5);

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal((1_600, 0), await gateway.UsageAsync()); // the primary can't have billed
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(2, row.Attempts);
        Assert.False(row.UsageEstimated);
    }

    [Fact]
    public async Task All_targets_timing_out_returns_502_and_settles_one_estimate_per_target()
    {
        // AC 15: targets that timed out after their body was sent are settled at the estimate, not released.
        var primary = new FakeProvider().Hang();
        var secondary = new FakeProvider().Hang();
        await using var gateway = await StartAsync(primary, secondary, attemptSeconds: 0.4);
        var estimate = gateway.Estimate(RequestBody);

        using var response = await gateway.PostAsync();

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_unavailable");
        Assert.Equal((2 * estimate, 0), await gateway.UsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(502, row.StatusCode);
        Assert.Equal("upstream_unavailable", row.ErrorCode);
        Assert.Equal(2, row.Attempts);
        Assert.True(row.UsageEstimated);
        Assert.Equal(2 * estimate, row.PromptTokens + row.CompletionTokens);
    }

    [Fact]
    public async Task Overall_deadline_ends_the_request_with_502_and_settles_the_attempt_in_flight_once_sent()
    {
        var primary = new FakeProvider().Hang();
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await StartAsync(primary, secondary, attemptSeconds: 30, overallSeconds: 0.5);
        var estimate = gateway.Estimate(RequestBody);

        var elapsed = Stopwatch.StartNew();
        using var response = await gateway.PostAsync();

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_unavailable");
        Assert.InRange(elapsed.Elapsed, TimeSpan.FromSeconds(0.5), BudgetGateway.WaitLimit);
        Assert.Equal(1, primary.CancelledCalls);
        Assert.Empty(secondary.Requests); // no time left for a fallback
        Assert.Equal((estimate, 0), await gateway.UsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(502, row.StatusCode);
        Assert.Equal(1, row.Attempts);
        Assert.True(row.UsageEstimated);
    }

    [Fact]
    public async Task Overall_deadline_before_the_body_was_sent_releases()
    {
        var primary = new FakeProvider().WithoutReadingBody().Hang();
        await using var gateway = await StartAsync(primary, new FakeProvider(), attemptSeconds: 30, overallSeconds: 0.5);

        using var response = await gateway.PostAsync();

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_unavailable");
        Assert.Equal((0, 0), await gateway.UsageAsync());
        Assert.False(Assert.Single(await gateway.LogRowsAsync()).UsageEstimated);
    }

    [Fact]
    public async Task Overall_deadline_after_a_timed_out_attempt_stops_before_the_next_target()
    {
        // The primary's timeout uses up the whole deadline: the secondary is never called, and nothing is reserved again.
        var primary = new FakeProvider().Hang();
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await StartAsync(primary, secondary, attemptSeconds: 0.5, overallSeconds: 0.5);
        var estimate = gateway.Estimate(RequestBody);

        using var response = await gateway.PostAsync();

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_unavailable");
        Assert.Empty(secondary.Requests);
        Assert.Equal((estimate, 0), await gateway.UsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(1, row.Attempts);
        Assert.True(row.UsageEstimated);
    }

    [Fact]
    public async Task Timeout_while_reading_a_success_body_returns_502_upstream_invalid_response_without_fallback()
    {
        // The 2xx status says the provider did the work; another call could bill twice (SPEC §5.1).
        var primary = new FakeProvider().RespondWith(_ => HangingBody(HttpStatusCode.OK));
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await StartAsync(primary, secondary, attemptSeconds: 0.5);
        var estimate = gateway.Estimate(RequestBody);

        using var response = await gateway.PostAsync();

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_invalid_response");
        Assert.Empty(secondary.Requests);
        Assert.Equal((estimate, 0), await gateway.UsageAsync());
        Assert.True(Assert.Single(await gateway.LogRowsAsync()).UsageEstimated);
    }

    [Fact]
    public async Task Timeout_while_reading_a_failure_body_falls_back_and_releases()
    {
        var primary = new FakeProvider().RespondWith(_ => HangingBody(HttpStatusCode.InternalServerError));
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await StartAsync(primary, secondary, attemptSeconds: 0.5);

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal((1_600, 0), await gateway.UsageAsync());
    }

    private static string Header(HttpResponseMessage response, string name) => Assert.Single(response.Headers.GetValues(name));

    private static HttpResponseMessage HangingBody(HttpStatusCode status)
    {
        var content = new StreamContent(new HangingStream());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return new HttpResponseMessage(status) { Content = content };
    }

    private Task<BudgetGateway> StartAsync(
        FakeProvider primary, FakeProvider secondary, double attemptSeconds, double overallSeconds = 5)
    {
        var settings = BudgetGateway.Settings();
        settings["Weir:Timeouts:AttemptSeconds"] = attemptSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        settings["Weir:Timeouts:OverallSeconds"] = overallSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return BudgetGateway.StartAsync(postgres, primary, settings: settings, secondary: secondary);
    }

    /// <summary>A response body whose bytes never arrive: every read waits until it is cancelled.</summary>
    private sealed class HangingStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
