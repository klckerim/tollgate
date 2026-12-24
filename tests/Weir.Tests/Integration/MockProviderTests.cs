using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Weir.MockProvider;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>
/// The MockProvider app itself (SPEC §5.8): deterministic completions, runtime modes and the token-protected control
/// endpoint. Gateway tests never use MockProvider; they use in-process fakes.
/// </summary>
public sealed class MockProviderTests
{
    private const string ControlToken = "test-control-token";
    private const string SlowSeconds = "5";
    private const string RequestBody = """{"model":"mock-model","messages":[{"role":"user","content":"hi"}]}""";

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Mock_ok_returns_deterministic_completion_with_usage()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero));
        await using var mock = Start(clock: clock);
        using var client = mock.CreateClient();

        using var first = await PostCompletionAsync(client);
        using var second = await PostCompletionAsync(client);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var firstBody = await first.Content.ReadAsStringAsync(CancellationToken);
        Assert.Equal(firstBody, await second.Content.ReadAsStringAsync(CancellationToken));

        using var json = JsonDocument.Parse(firstBody);
        var root = json.RootElement;
        Assert.Equal("chat.completion", root.GetProperty("object").GetString());
        Assert.Equal("mock-model", root.GetProperty("model").GetString());
        Assert.Equal(clock.GetUtcNow().ToUnixTimeSeconds(), root.GetProperty("created").GetInt64());
        Assert.Equal("assistant", root.GetProperty("choices")[0].GetProperty("message").GetProperty("role").GetString());
        var usage = root.GetProperty("usage");
        Assert.Equal(10, usage.GetProperty("prompt_tokens").GetInt32());
        Assert.Equal(20, usage.GetProperty("completion_tokens").GetInt32());
        Assert.Equal(30, usage.GetProperty("total_tokens").GetInt32());
    }

    [Theory]
    [InlineData("""{"messages":[]}""")]
    [InlineData("""{"model":42}""")]
    [InlineData("not json")]
    public async Task Mock_rejects_a_request_without_a_string_model(string body)
    {
        await using var mock = Start();
        using var client = mock.CreateClient();

        using var response = await client.PostAsync("/v1/chat/completions", Json(body), CancellationToken);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadRequest, "invalid_request_error", "invalid_request");
    }

    [Fact]
    public async Task Mock_rate_limited_mode_returns_429_openai_error()
    {
        await using var mock = Start();
        using var client = mock.CreateClient();
        await SetModeAsync(client, "rate_limited");

        using var response = await PostCompletionAsync(client);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.TooManyRequests, "rate_limit_error", "rate_limit_exceeded");
        Assert.Equal(TimeSpan.FromSeconds(1), response.Headers.RetryAfter?.Delta);
    }

    [Fact]
    public async Task Mock_server_error_mode_returns_500()
    {
        await using var mock = Start();
        using var client = mock.CreateClient();
        await SetModeAsync(client, "server_error");

        using var response = await PostCompletionAsync(client);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.InternalServerError, "api_error", "server_error");
    }

    [Fact]
    public async Task Mode_switch_back_to_ok_serves_completions_again()
    {
        await using var mock = Start();
        using var client = mock.CreateClient();
        await SetModeAsync(client, "server_error");
        await SetModeAsync(client, "ok");

        using var response = await PostCompletionAsync(client);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ok", await GetModeAsync(client));
    }

    [Fact]
    public async Task Mock_slow_mode_delays_response()
    {
        var clock = new SignallingClock(TimeSpan.FromSeconds(double.Parse(SlowSeconds, System.Globalization.CultureInfo.InvariantCulture)));
        await using var mock = Start(clock: clock);
        using var client = mock.CreateClient();
        await SetModeAsync(client, "slow");

        var pending = PostCompletionAsync(client);
        await clock.DelayStarted.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken);

        clock.Advance(TimeSpan.FromSeconds(4.9));
        await Task.Delay(50, CancellationToken); // a negative check: the delay must not have ended yet
        Assert.False(pending.IsCompleted);

        clock.Advance(TimeSpan.FromSeconds(0.1));
        using var response = await pending.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Mock_hang_mode_ends_when_client_cancels()
    {
        var clock = new FakeTimeProvider();
        var probe = new CompletionProbe();
        await using var mock = Start(clock: clock, probe: probe);
        using var client = mock.CreateClient();
        await SetModeAsync(client, "hang");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);

        var pending = client.PostAsync("/v1/chat/completions", Json(RequestBody), cancel.Token);
        await probe.Started.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken);
        clock.Advance(TimeSpan.FromDays(1)); // no amount of time answers a hanging request
        await Task.Delay(50, CancellationToken); // a negative check
        Assert.False(pending.IsCompleted);
        Assert.False(probe.Finished.IsCompleted);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken));
        // The server side saw the abort too: the handler ended instead of hanging on.
        await probe.Finished.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken);
    }

    [Fact]
    public async Task Mock_rejects_an_oversized_body_with_413()
    {
        await using var mock = Start();
        using var client = mock.CreateClient();
        var padding = new string('x', MockEndpoints.MaxCompletionBodyBytes);

        using var response = await client.PostAsync(
            "/v1/chat/completions", Json($$"""{"model":"mock-model","pad":"{{padding}}"}"""), CancellationToken);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.RequestEntityTooLarge, "invalid_request_error", "request_too_large");
    }

    [Fact]
    public async Task Mock_rejects_an_overlong_model()
    {
        await using var mock = Start();
        using var client = mock.CreateClient();
        var model = new string('m', MockEndpoints.MaxModelLength + 1);

        using var response = await client.PostAsync("/v1/chat/completions", Json($$"""{"model":"{{model}}"}"""), CancellationToken);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadRequest, "invalid_request_error", "invalid_request");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Bearer wrong-token")]
    [InlineData("Basic dGVzdC1jb250cm9sLXRva2Vu")]
    [InlineData("test-control-token")]
    public async Task Control_endpoint_rejects_missing_or_wrong_token(string? authorization)
    {
        await using var mock = Start();
        using var client = mock.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/_control/mode") { Content = Json("""{"mode":"hang"}""") };
        if (authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        using var response = await client.SendAsync(request, CancellationToken);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.Unauthorized, "invalid_request_error", "invalid_control_token");
        using var completion = await PostCompletionAsync(client);
        Assert.Equal(HttpStatusCode.OK, completion.StatusCode); // the mode did not change
    }

    [Theory]
    [InlineData("not json", "application/json")]
    [InlineData("""{"mode":"hang"}""", "text/plain")]
    public async Task Control_endpoint_checks_the_token_before_reading_the_body(string body, string contentType)
    {
        await using var mock = Start();
        await using var disabled = Start(controlToken: "");
        using var client = mock.CreateClient();
        using var disabledClient = disabled.CreateClient();

        using var wrong = new HttpRequestMessage(HttpMethod.Post, "/_control/mode")
        {
            Content = new StringContent(body, Encoding.UTF8, contentType),
        };
        wrong.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-token");
        using var wrongResponse = await client.SendAsync(wrong, CancellationToken);
        using var disabledResponse = await disabledClient.PostAsync(
            "/_control/mode", new StringContent(body, Encoding.UTF8, contentType), CancellationToken);

        await OpenAiErrorAssert.HasErrorAsync(wrongResponse, HttpStatusCode.Unauthorized, "invalid_request_error", "invalid_control_token");
        Assert.Equal(HttpStatusCode.NotFound, disabledResponse.StatusCode);
    }

    [Theory]
    [InlineData("short-token")]
    [InlineData(" padded-control-token ")]
    public async Task Weak_control_token_fails_startup(string token)
    {
        await using var mock = Start(controlToken: token);

        var failure = mock.StartupFailure();

        Assert.Contains("MockProvider:ControlToken", failure, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Control_endpoint_is_disabled_without_configured_token()
    {
        await using var mock = Start(controlToken: "");
        using var client = mock.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/_control/mode") { Content = Json("""{"mode":"hang"}""") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "");
        using var post = await client.SendAsync(request, CancellationToken);
        using var get = await client.GetAsync("/_control/mode", CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
    }

    [Theory]
    [InlineData("""{"mode":"chaos"}""")]
    [InlineData("""{"mode":"OK"}""")]
    [InlineData("""{}""")]
    public async Task Control_endpoint_rejects_unknown_mode(string body)
    {
        await using var mock = Start();
        using var client = mock.CreateClient();

        using var response = await SendControlAsync(client, HttpMethod.Post, body);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadRequest, "invalid_request_error", "invalid_mode");
        Assert.Equal("ok", await GetModeAsync(client));
    }

    [Fact]
    public async Task Control_endpoint_rejects_an_oversized_body_with_413()
    {
        await using var mock = Start();
        using var client = mock.CreateClient();
        var padding = new string('x', MockEndpoints.MaxControlBodyBytes);

        using var response = await SendControlAsync(client, HttpMethod.Post, $$"""{"mode":"hang","pad":"{{padding}}"}""");

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.RequestEntityTooLarge, "invalid_request_error", "request_too_large");
        Assert.Equal("ok", await GetModeAsync(client));
    }

    private static MockProviderFactory Start(
        string controlToken = ControlToken, TimeProvider? clock = null, CompletionProbe? probe = null) =>
        new(controlToken, clock, probe);

    private static Task<HttpResponseMessage> PostCompletionAsync(HttpClient client) =>
        client.PostAsync("/v1/chat/completions", Json(RequestBody), CancellationToken);

    private static async Task SetModeAsync(HttpClient client, string mode)
    {
        using var response = await SendControlAsync(client, HttpMethod.Post, $$"""{"mode":"{{mode}}"}""");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    private static async Task<string?> GetModeAsync(HttpClient client)
    {
        using var response = await SendControlAsync(client, HttpMethod.Get, body: null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(CancellationToken);
        return body.GetProperty("mode").GetString();
    }

    private static async Task<HttpResponseMessage> SendControlAsync(HttpClient client, HttpMethod method, string? body)
    {
        using var request = new HttpRequestMessage(method, "/_control/mode");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ControlToken);
        if (body is not null)
        {
            request.Content = Json(body);
        }

        return await client.SendAsync(request, CancellationToken);
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    /// <summary>MockProvider in-process. Its entry point is <see cref="MockProviderApp"/>; any public type of the assembly works.</summary>
    private sealed class MockProviderFactory(string controlToken, TimeProvider? clock, CompletionProbe? probe)
        : WebApplicationFactory<MockProviderOptions>
    {
        private readonly HostStartupErrors _startupErrors = new();

        /// <summary>Starts the app expecting startup to fail (see <see cref="HostStartupErrors"/>).</summary>
        public string StartupFailure() => _startupErrors.Describe(() => CreateClient());

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("MockProvider:ControlToken", controlToken);
            builder.UseSetting("MockProvider:SlowSeconds", SlowSeconds);
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<ILoggerProvider>(_startupErrors);

                if (clock is not null)
                {
                    services.AddSingleton(clock);
                }

                if (probe is not null)
                {
                    services.AddSingleton<IStartupFilter>(probe);
                }
            });
        }
    }

    /// <summary>Signals when a chat completion request enters the server's pipeline and when its handling ends.</summary>
    private sealed class CompletionProbe : IStartupFilter
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public Task Finished => _finished.Task;

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, handler) =>
            {
                if (!context.Request.Path.StartsWithSegments("/v1/chat/completions"))
                {
                    await handler(context);
                    return;
                }

                _started.TrySetResult();
                try
                {
                    await handler(context);
                }
                finally
                {
                    _finished.TrySetResult();
                }
            });
            next(app);
        };
    }

    /// <summary>A manual clock that signals when a timer with the given due time is created (the slow-mode delay).</summary>
    private sealed class SignallingClock(TimeSpan delay) : FakeTimeProvider
    {
        private readonly TaskCompletionSource _delayStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task DelayStarted => _delayStarted.Task;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == delay)
            {
                _delayStarted.TrySetResult();
            }

            return timer;
        }
    }
}
