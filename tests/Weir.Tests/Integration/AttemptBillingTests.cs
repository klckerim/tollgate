using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Weir.Gateway.Endpoints;
using Weir.Gateway.Providers;
using Weir.Gateway.Routing;
using Weir.Gateway.Usage;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>
/// ADR-0003's failure paths around a fallback (after an attempt was billed at the estimate), and "sent" as a real
/// <see cref="SocketsHttpHandler"/> sees it against a loopback server.
/// </summary>
public sealed class AttemptBillingTests(PostgresFixture postgres)
{
    private const string RequestBody = BudgetGateway.RequestBody;
    private const string WriterBody = """{"model":"writer","messages":[{"role":"user","content":"hi"}]}""";
    private const string SmartBody = """{"model":"smart","messages":[{"role":"user","content":"hi"}]}""";
    private const string CompletionBody = """
        {"id":"chatcmpl-5","object":"chat.completion","choices":[],"usage":{"prompt_tokens":1000,"completion_tokens":600,"total_tokens":1600}}
        """;

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Client_that_leaves_during_the_secondary_after_a_billed_primary_settles_both_estimates()
    {
        // AC 15b after a fallback: the row covers both attempts.
        var primary = new FakeProvider().Throw(new HttpRequestException("connection reset"));
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondary = new FakeProvider().Hang(called);
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary, secondary: secondary);
        var estimate = gateway.Estimate(RequestBody);

        using var client = new CancellationTokenSource();
        var sending = gateway.PostAsync(cancellationToken: client.Token);
        await called.Task.WaitAsync(BudgetGateway.WaitLimit, CancellationToken);
        await client.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending);

        var row = await gateway.WaitForLogRowAsync();
        Assert.Equal(1, secondary.CancelledCalls);
        Assert.Equal(ChatCompletionHandler.ClientClosedRequest, row.StatusCode);
        Assert.Equal("secondary", row.Provider);
        Assert.Equal(2, row.Attempts);
        Assert.True(row.UsageEstimated);
        Assert.Equal(2 * estimate, row.PromptTokens + row.CompletionTokens);
        Assert.Equal((2 * estimate, 0), await gateway.UsageAsync());
    }

    [Fact]
    public async Task Billed_primary_then_open_secondary_releases_the_new_reservation_and_returns_502()
    {
        var primary = new FakeProvider().Throw(new HttpRequestException("connection reset"));
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.ServiceUnavailable, "{}");
        var settings = BudgetGateway.Settings();
        settings["Weir:CircuitBreaker:MinimumThroughput"] = "2";
        await using var gateway = await BudgetGateway.StartAsync(
            postgres, primary, settings: settings, secondary: secondary, aliases: ["fast", "smart"]);
        var estimate = gateway.Estimate(RequestBody);
        for (var i = 0; i < 2; i++)
        {
            using var opening = await gateway.PostAsync(SmartBody); // opens the secondary's circuit, released
        }

        using var response = await gateway.PostAsync();

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_unavailable");
        Assert.Equal(2, secondary.Requests.Count); // skipped this time
        Assert.Equal((estimate, 0), await gateway.UsageAsync()); // the billed primary only; nothing left reserved
        var row = (await gateway.LogRowsAsync()).OrderBy(r => r.Id).Last();
        Assert.Equal("primary", row.Provider);
        Assert.Equal(1, row.Attempts);
        Assert.True(row.UsageEstimated);
        Assert.Equal(estimate, row.PromptTokens + row.CompletionTokens);
    }

    [Fact]
    public async Task Failed_settle_of_a_billed_attempt_is_counted_and_the_fallback_still_serves()
    {
        var primary = new FakeProvider();
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary, secondary: secondary);
        primary.RespondWith(async (_, _) =>
        {
            // Take the reservation away, so settling it would drive reserved_tokens below zero and roll back.
            await gateway.ExecuteAsync("UPDATE daily_usage SET reserved_tokens = 0");
            throw new HttpRequestException("connection reset");
        });
        using var settleFailures = new MetricRecorder(gateway.Services, WeirMetrics.MeterName, "weir.settle.failures");

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, settleFailures.Total);
        Assert.Equal((1_600, 0), await gateway.UsageAsync());
        Assert.Single(await gateway.LogRowsAsync());
    }

    [Fact]
    public async Task New_reservation_after_midnight_is_made_and_settled_on_its_own_day()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 23, 59, 59, 500, TimeSpan.Zero));
        var primary = new FakeProvider().RespondWith(_ =>
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            throw new HttpRequestException("connection reset");
        });
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary, secondary: secondary, clock: clock);
        var estimate = gateway.Estimate(RequestBody);

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal((estimate, 0), await gateway.UsageAsync(BudgetGateway.Today)); // the billed primary
        Assert.Equal((1_600, 0), await gateway.UsageAsync(BudgetGateway.Today.AddDays(1))); // the secondary
        Assert.Equal(
            (BudgetGateway.Limit - 1_600).ToString(CultureInfo.InvariantCulture),
            Assert.Single(response.Headers.GetValues("x-weir-budget-remaining")));
    }

    [Fact]
    public async Task Refused_connection_on_a_real_handler_releases()
    {
        // Nothing listens on port 1: the body is never handed to the transport.
        await using var gateway = await StartWithRealPrimaryAsync("http://127.0.0.1:1/v1");

        using var response = await gateway.PostAsync(WriterBody);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_unavailable");
        Assert.Equal((0, 0), await gateway.UsageAsync());
        Assert.False(Assert.Single(await gateway.LogRowsAsync()).UsageEstimated);
    }

    [Fact]
    public async Task Connect_timeout_on_a_real_handler_releases_and_falls_back_long_before_the_attempt_timeout()
    {
        // The connect never completes; only SocketsHttpHandler.ConnectTimeout can end it. It keeps its own clock
        // (no TimeProvider), so the test uses a short real value; the attempt timeout runs on the fixed fake clock and
        // never fires.
        var connectCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        var settings = BudgetGateway.Settings();
        settings["Weir:Providers:primary:BaseUrl"] = "http://127.0.0.1:1/v1";
        settings["Weir:Timeouts:ConnectSeconds"] = "0.2";
        await using var gateway = await BudgetGateway.StartAsync(
            postgres,
            primary: null,
            settings: settings,
            secondary: secondary,
            configureServices: services => services.AddHttpClient(ProviderClients.ClientName("primary"))
                .ConfigurePrimaryHttpMessageHandler((handler, _) => ((SocketsHttpHandler)handler).ConnectCallback =
                    async (_, token) =>
                    {
                        using var registration = token.Register(() => connectCancelled.TrySetResult());
                        await Task.Delay(Timeout.Infinite, token);
                        throw new InvalidOperationException("Unreachable: the delay only ends by cancellation.");
                    }));

        using var response = await gateway.PostAsync(RequestBody);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("secondary", Assert.Single(response.Headers.GetValues("x-weir-provider")));
        Assert.Equal("2", Assert.Single(response.Headers.GetValues("x-weir-attempts")));
        Assert.True(connectCancelled.Task.IsCompleted);
        Assert.Single(secondary.Requests);
        // The primary's reservation was released: only the secondary's reported usage is counted.
        Assert.Equal((1_600, 0), await gateway.UsageAsync());
    }

    [Fact]
    public async Task Connection_reset_after_the_body_was_received_on_a_real_handler_settles_the_estimate()
    {
        await using var server = new ResettingServer();
        await using var gateway = await StartWithRealPrimaryAsync($"http://127.0.0.1:{server.Port}/v1");
        var estimate = gateway.Estimate(WriterBody);

        using var response = await gateway.PostAsync(WriterBody);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_unavailable");
        Assert.True(await server.ReceivedFullRequest.Task.WaitAsync(BudgetGateway.WaitLimit, CancellationToken));
        Assert.Equal((estimate, 0), await gateway.UsageAsync());
        Assert.True(Assert.Single(await gateway.LogRowsAsync()).UsageEstimated);
    }

    [Fact]
    public async Task Attempt_with_an_already_cancelled_token_is_cancelled_not_a_bug()
    {
        var primary = new FakeProvider();
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary);
        var forwarder = gateway.Services.GetRequiredService<ProviderForwarder>();
        var attempt = forwarder.Prepare(new RouteTarget("primary", "primary-fast-model"), new() { ["messages"] = new System.Text.Json.Nodes.JsonArray() });

        var result = await forwarder.SendAsync(attempt, new CancellationToken(canceled: true));

        Assert.Equal(AttemptOutcome.Cancelled, result.Outcome);
        Assert.False(result.RequestSent);
        Assert.Empty(primary.Requests);
    }

    private Task<BudgetGateway> StartWithRealPrimaryAsync(string baseUrl)
    {
        var settings = BudgetGateway.Settings();
        settings["Weir:Providers:primary:BaseUrl"] = baseUrl; // http is allowed for loopback
        settings["Weir:Timeouts:AttemptSeconds"] = "3";
        return BudgetGateway.StartAsync(postgres, primary: null, settings: settings);
    }

    /// <summary>Accepts one connection, reads the whole request (headers and body), then resets the connection.</summary>
    private sealed class ResettingServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Task _serving;

        public ResettingServer()
        {
            _listener.Start();
            _serving = ServeAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public TaskCompletionSource<bool> ReceivedFullRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            try
            {
                await _serving;
            }
            catch (Exception exception) when (exception is SocketException or ObjectDisposedException or IOException)
            {
                // Stopped before or while serving.
            }
        }

        private async Task ServeAsync()
        {
            using var client = await _listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var received = new MemoryStream();
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(buffer)) > 0)
            {
                received.Write(buffer, 0, read);
                if (IsComplete(received.ToArray()))
                {
                    ReceivedFullRequest.TrySetResult(true);
                    break;
                }
            }

            // RST instead of FIN: the client sees a reset with no response at all.
            client.Client.LingerState = new LingerOption(true, 0);
            client.Client.Close();
        }

        private static bool IsComplete(byte[] request)
        {
            var text = Encoding.ASCII.GetString(request);
            var headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (headerEnd < 0)
            {
                return false;
            }

            var lengthLine = text[..headerEnd].Split("\r\n")
                .FirstOrDefault(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
            var length = lengthLine is null ? 0 : int.Parse(lengthLine["Content-Length:".Length..].Trim(), CultureInfo.InvariantCulture);
            return request.Length >= headerEnd + 4 + length;
        }
    }
}
