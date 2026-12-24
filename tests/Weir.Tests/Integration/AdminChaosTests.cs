using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Weir.Gateway.Admin;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>
/// Console criterion C8 (SPEC §14.4, §14.5): <c>/admin/chaos/mode</c> switches the selected MockProvider with its
/// control token, which never comes back. The MockProvider control call goes to a stub handler (CLAUDE.md).
/// </summary>
public sealed class AdminChaosTests(PostgresFixture postgres)
{
    private const string AdminKey = AdminAuthenticationTests.AdminKey;
    private const string TokenA = "control-token-a-0123456789abcdef";
    private const string TokenB = "control-token-b-0123456789abcdef";
    private const string BaseUrlA = "http://127.0.0.1:5090";
    private const string BaseUrlB = "http://127.0.0.1:5091";

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("""{"mode":"server_error"}""", "a", "server_error")]
    [InlineData("""{"mode":"hang","target":null}""", "a", "hang")]
    [InlineData("""{"target":"a","mode":"slow"}""", "a", "slow")]
    [InlineData("""{"mode":"rate_limited","target":"b"}""", "b", "rate_limited")]
    [InlineData("""{"mode":"ok","target":"b"}""", "b", "ok")]
    public async Task Chaos_mode_post_forwards_the_mode_to_the_selected_mock_provider_with_its_control_token(
        string body, string target, string mode)
    {
        var mock = new FakeProvider().RespondWith(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        await using var gateway = await StartAsync(mock);

        using var response = await PostModeAsync(gateway, body);
        var responseText = await response.Content.ReadAsStringAsync(CancellationToken);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var call = Assert.Single(mock.Requests);
        Assert.Equal(HttpMethod.Post, call.Method);
        Assert.Equal(new Uri($"{(target == "a" ? BaseUrlA : BaseUrlB)}/_control/mode"), call.Uri);
        Assert.Equal($"Bearer {(target == "a" ? TokenA : TokenB)}", call.Headers["Authorization"]);
        using var sent = JsonDocument.Parse(call.Body);
        Assert.Equal(["mode"], sent.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal(mode, sent.RootElement.GetProperty("mode").GetString());
        Assert.DoesNotContain(TokenA, responseText, StringComparison.Ordinal);
        Assert.DoesNotContain(TokenB, responseText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Chaos_mode_post_sends_neither_the_admin_key_nor_anything_else_from_the_client()
    {
        var mock = new FakeProvider().RespondWith(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        await using var gateway = await StartAsync(mock);
        using var admin = gateway.ClientWithKey(AdminKey);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/chaos/mode")
        {
            Content = new StringContent("""{"mode":"ok"}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Cookie", "session=browser");
        request.Headers.Add("X-Custom", "from-browser");

        using var response = await admin.SendAsync(request, CancellationToken);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var call = Assert.Single(mock.Requests);
        Assert.DoesNotContain(AdminKey, string.Join("\n", call.Headers.Values), StringComparison.Ordinal);
        Assert.False(call.Headers.ContainsKey("Cookie"));
        Assert.False(call.Headers.ContainsKey("X-Custom"));
    }

    [Theory]
    [InlineData("""{"mode":"explode"}""")]
    [InlineData("""{"mode":"OK"}""")]
    [InlineData("""{"mode":1}""")]
    [InlineData("""{"mode":null}""")]
    [InlineData("""{"target":"a"}""")]
    [InlineData("""{}""")]
    [InlineData("""{"mode":"ok","target":"c"}""")]
    [InlineData("""{"mode":"ok","target":"A"}""")]
    [InlineData("""{"mode":"ok","target":1}""")]
    [InlineData("""{"mode":"ok","mode":"hang"}""")]
    [InlineData("""{"mode":"ok","target":"a","target":"b"}""")]
    [InlineData("""{"mode":"ok","extra":true}""")]
    [InlineData("""{"mode":"\ud800"}""")]
    [InlineData("""{"\ud800":"ok"}""")]
    [InlineData("""{"mode":"ok","target":"\udfff"}""")]
    [InlineData("""{"mode":"ok"} {}""")]
    [InlineData("""{"mode":"ok" """)]
    [InlineData("""["ok"]""")]
    [InlineData("""not json""")]
    [InlineData("")]
    public async Task Chaos_mode_post_with_an_invalid_mode_or_target_returns_400_without_an_upstream_call(string body)
    {
        var mock = new FakeProvider();
        await using var gateway = await StartAsync(mock);

        using var response = await PostModeAsync(gateway, body);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadRequest, "invalid_request_error", "invalid_request");
        Assert.Empty(mock.Requests);
    }

    [Fact]
    public async Task Chaos_mode_post_to_a_target_that_is_not_configured_returns_400_without_an_upstream_call()
    {
        var mock = new FakeProvider();
        var settings = Settings();
        settings.Remove("Weir:Admin:MockControl:Targets:b:BaseUrl");
        settings.Remove("Weir:Admin:MockControl:Targets:b:Token");
        await using var gateway = await StartAsync(mock, settings: settings);

        using var response = await PostModeAsync(gateway, """{"mode":"ok","target":"b"}""");

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadRequest, "invalid_request_error", "invalid_request");
        Assert.Empty(mock.Requests);
    }

    [Fact]
    public async Task Chaos_mode_post_with_a_body_over_the_limit_returns_413_without_an_upstream_call()
    {
        var mock = new FakeProvider();
        await using var gateway = await StartAsync(mock);

        using var response = await PostModeAsync(gateway, $$"""{"mode":"ok","pad":"{{new string('x', AdminChaos.MaxBodyBytes)}}"}""");

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.RequestEntityTooLarge, "invalid_request_error", "payload_too_large");
        Assert.Empty(mock.Requests);
    }

    [Fact]
    public async Task Chaos_mode_post_with_a_chunked_body_over_the_limit_returns_413_without_an_upstream_call()
    {
        var mock = new FakeProvider();
        await using var gateway = await StartAsync(mock);
        using var admin = gateway.ClientWithKey(AdminKey);
        // No Content-Length: the cap must hold while streaming, too.
        using var content = new StreamContent(new MemoryStream(
            Encoding.UTF8.GetBytes($$"""{"mode":"ok","pad":"{{new string('x', AdminChaos.MaxBodyBytes)}}"}""")));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/chaos/mode") { Content = content };
        request.Headers.TransferEncodingChunked = true;

        using var response = await admin.SendAsync(request, CancellationToken);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.RequestEntityTooLarge, "invalid_request_error", "payload_too_large");
        Assert.Empty(mock.Requests);
    }

    [Fact]
    public async Task Chaos_mode_post_when_mock_provider_answers_more_than_the_response_cap_returns_502()
    {
        var mock = new FakeProvider().RespondWith(HttpStatusCode.OK, new string(' ', AdminChaos.MaxResponseBytes + 1));
        await using var gateway = await StartAsync(mock);

        using var response = await PostModeAsync(gateway, """{"mode":"ok"}""");

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_unavailable");
    }

    [Fact]
    public async Task Chaos_mode_get_lists_an_answer_over_the_response_cap_as_null()
    {
        var oversized = $$"""{"mode":"ok","pad":"{{new string('x', AdminChaos.MaxResponseBytes)}}"}""";
        var mock = new FakeProvider().RespondWith(HttpStatusCode.OK, oversized);
        await using var gateway = await StartAsync(mock);
        using var admin = gateway.ClientWithKey(AdminKey);

        using var response = await admin.GetAsync("/admin/chaos/mode", CancellationToken);

        Assert.Equal(
            """{"targets":[{"target":"a","mode":null},{"target":"b","mode":null}]}""",
            await response.Content.ReadAsStringAsync(CancellationToken));
    }

    [Fact]
    public async Task Chaos_mode_get_lists_a_target_that_does_not_answer_in_time_as_null_and_the_other_with_its_mode()
    {
        var clock = new FakeTimeProvider(BudgetGateway.Now);
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mock = new FakeProvider().RespondWith(async (request, token) =>
        {
            if (request.Uri!.Port == 5090)
            {
                return FakeProvider.Json(HttpStatusCode.OK, """{"mode":"slow"}""");
            }

            called.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("Unreachable: the delay only ends by cancellation.");
        });
        await using var gateway = await StartAsync(mock, clock: clock);
        using var admin = gateway.ClientWithKey(AdminKey);

        var pending = admin.GetAsync("/admin/chaos/mode", CancellationToken);
        await called.Task.WaitAsync(BudgetGateway.WaitLimit, CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(5));
        using var response = await pending.WaitAsync(BudgetGateway.WaitLimit, CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            """{"targets":[{"target":"a","mode":"slow"},{"target":"b","mode":null}]}""",
            await response.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal(1, mock.CancelledCalls);
    }

    // The stub replaces the primary handler, so a 3xx here only proves it counts as a failure; that redirects and
    // cookies are off is the handler's configuration (AdminChaos.AddAdminChaos), not exercised by these tests.
    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Redirect)]
    public async Task Chaos_mode_post_when_mock_provider_answers_non_2xx_returns_502(HttpStatusCode status)
    {
        // MockProvider's body could echo anything; it is never passed on.
        var mock = new FakeProvider().RespondWith(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent($"echo {TokenA}", Encoding.UTF8, "text/plain"),
            Headers = { Location = new Uri("http://127.0.0.1:9/elsewhere") },
        });
        await using var gateway = await StartAsync(mock);

        using var response = await PostModeAsync(gateway, """{"mode":"server_error"}""");
        var text = await response.Content.ReadAsStringAsync(CancellationToken);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_unavailable");
        Assert.DoesNotContain(TokenA, text, StringComparison.Ordinal);
        Assert.Single(mock.Requests);
    }

    [Fact]
    public async Task Chaos_mode_post_when_mock_provider_is_unreachable_returns_502()
    {
        var mock = new FakeProvider().Throw(new HttpRequestException("Connection refused (127.0.0.1:5090)"));
        await using var gateway = await StartAsync(mock);

        using var response = await PostModeAsync(gateway, """{"mode":"server_error"}""");

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_unavailable");
    }

    [Fact]
    public async Task Chaos_mode_post_when_mock_provider_does_not_answer_in_time_returns_502()
    {
        var clock = new FakeTimeProvider(BudgetGateway.Now);
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mock = new FakeProvider().Hang(called);
        await using var gateway = await StartAsync(mock, clock: clock);

        var pending = PostModeAsync(gateway, """{"mode":"server_error"}""");
        await called.Task.WaitAsync(BudgetGateway.WaitLimit, CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(4.9));
        Assert.False(pending.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(0.1));
        using var response = await pending.WaitAsync(BudgetGateway.WaitLimit, CancellationToken);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_unavailable");
        Assert.Equal(1, mock.CancelledCalls);
    }

    [Fact]
    public async Task Chaos_mode_get_lists_every_target_with_null_for_one_that_does_not_answer()
    {
        var mock = new FakeProvider().RespondWith(request => request.Uri!.Port == 5090
            ? FakeProvider.Json(HttpStatusCode.OK, """{"mode":"server_error"}""")
            : throw new HttpRequestException("Connection refused"));
        await using var gateway = await StartAsync(mock);
        using var admin = gateway.ClientWithKey(AdminKey);

        using var response = await admin.GetAsync("/admin/chaos/mode", CancellationToken);
        var text = await response.Content.ReadAsStringAsync(CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("""{"targets":[{"target":"a","mode":"server_error"},{"target":"b","mode":null}]}""", text);
        Assert.All(mock.Requests, call => Assert.Equal(HttpMethod.Get, call.Method));
        Assert.Equal(
            [$"Bearer {TokenA}", $"Bearer {TokenB}"],
            mock.Requests.OrderBy(r => r.Uri!.Port).Select(r => r.Headers["Authorization"]));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"mode":"explode"}""")]
    [InlineData(HttpStatusCode.OK, """not json""")]
    [InlineData(HttpStatusCode.OK, """{"mode":1}""")]
    [InlineData(HttpStatusCode.OK, """{"mode":"\ud800"}""")]
    [InlineData(HttpStatusCode.InternalServerError, """{"mode":"ok"}""")]
    public async Task Chaos_mode_get_lists_an_unreadable_answer_as_null(HttpStatusCode status, string body)
    {
        var mock = new FakeProvider().RespondWith(status, body);
        await using var gateway = await StartAsync(mock);
        using var admin = gateway.ClientWithKey(AdminKey);

        using var response = await admin.GetAsync("/admin/chaos/mode", CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            """{"targets":[{"target":"a","mode":null},{"target":"b","mode":null}]}""",
            await response.Content.ReadAsStringAsync(CancellationToken));
    }

    [Fact]
    public async Task Chaos_without_configured_targets_returns_404_and_info_reports_it_off()
    {
        var mock = new FakeProvider();
        var settings = BudgetGateway.Settings();
        settings["Weir:Admin:ApiKey"] = AdminKey;
        await using var gateway = await StartAsync(mock, settings: settings);
        using var admin = gateway.ClientWithKey(AdminKey);

        using var get = await admin.GetAsync("/admin/chaos/mode", CancellationToken);
        using var post = await PostModeAsync(gateway, """{"mode":"ok"}""");
        using var info = await admin.GetAsync("/admin/info", CancellationToken);
        using var infoBody = JsonDocument.Parse(await info.Content.ReadAsStringAsync(CancellationToken));

        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
        Assert.False(infoBody.RootElement.GetProperty("chaosEnabled").GetBoolean());
        Assert.Empty(mock.Requests);
    }

    [Fact]
    public async Task Chaos_with_configured_targets_is_reported_on_in_info()
    {
        await using var gateway = await StartAsync(new FakeProvider());
        using var admin = gateway.ClientWithKey(AdminKey);

        using var info = await admin.GetAsync("/admin/info", CancellationToken);
        var text = await info.Content.ReadAsStringAsync(CancellationToken);

        using var body = JsonDocument.Parse(text);
        Assert.True(body.RootElement.GetProperty("chaosEnabled").GetBoolean());
        Assert.DoesNotContain(TokenA, text, StringComparison.Ordinal);
        Assert.DoesNotContain(TokenB, text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("none", "GET")]
    [InlineData("wrong", "POST")]
    [InlineData("tenant", "POST")]
    [InlineData("tenant", "GET")]
    public async Task Chaos_without_the_admin_key_returns_401_without_an_upstream_call(string key, string method)
    {
        var mock = new FakeProvider();
        await using var gateway = await StartAsync(mock);
        using var request = new HttpRequestMessage(new HttpMethod(method), "/admin/chaos/mode");
        if (method == "POST")
        {
            request.Content = new StringContent("""{"mode":"hang"}""", Encoding.UTF8, "application/json");
        }

        using var client = gateway.ClientWithKey("wrong-admin-key-0123456789abcdefghijklmnop");
        if (key == "none")
        {
            client.DefaultRequestHeaders.Authorization = null;
        }

        // The gateway's own client carries the tenant's key.
        using var response = key == "tenant"
            ? await gateway.SendAsync(request)
            : await client.SendAsync(request, CancellationToken);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.Unauthorized, "authentication_error", "invalid_api_key");
        Assert.Empty(mock.Requests);
    }

    [Fact]
    public async Task Control_token_appears_in_no_exported_log_or_server_span_on_success_and_failure_paths()
    {
        var recorder = new LogExportRecorder();
        using var spans = new SpanRecorder();
        var mock = new FakeProvider().RespondWith(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var settings = Settings();
        settings["Logging:LogLevel:Default"] = "Trace";
        await using var gateway = await StartAsync(mock, settings: settings, configureServices: recorder.AddTo);
        using var admin = gateway.ClientWithKey(AdminKey);

        (await PostModeAsync(gateway, """{"mode":"server_error","target":"b"}""")).Dispose();
        mock.RespondWith(HttpStatusCode.OK, """{"mode":"server_error"}""");
        (await admin.GetAsync("/admin/chaos/mode", CancellationToken)).Dispose();
        mock.RespondWith(HttpStatusCode.Unauthorized, """{"error":"bad token"}""");
        (await PostModeAsync(gateway, """{"mode":"ok"}""")).Dispose();
        mock.Throw(new HttpRequestException("Connection refused"));
        (await PostModeAsync(gateway, """{"mode":"ok"}""")).Dispose();
        (await admin.GetAsync("/admin/chaos/mode", CancellationToken)).Dispose();

        Assert.Contains(recorder.Records, r => r.Text.Contains("set to server_error", StringComparison.Ordinal));
        Assert.Contains(recorder.Records, r => r.Text.Contains("could not be switched", StringComparison.Ordinal));
        // The stub replaces the primary handler, so the HttpClient's own span (method, URI, status: no headers) isn't
        // produced here; the server span shows the listener sees this app.
        Assert.Contains(spans.Texts, t => t.Contains("/admin/chaos/mode", StringComparison.Ordinal));
        foreach (var secret in new[] { TokenA, TokenB, AdminKey })
        {
            Assert.DoesNotContain(recorder.Records, r => r.Text.Contains(secret, StringComparison.Ordinal));
            Assert.DoesNotContain(spans.Texts, t => t.Contains(secret, StringComparison.Ordinal));
        }
    }

    private static Dictionary<string, string?> Settings()
    {
        var settings = BudgetGateway.Settings();
        settings["Weir:Admin:ApiKey"] = AdminKey;
        settings["Weir:Admin:MockControl:Targets:a:BaseUrl"] = BaseUrlA;
        settings["Weir:Admin:MockControl:Targets:a:Token"] = TokenA;
        settings["Weir:Admin:MockControl:Targets:b:BaseUrl"] = BaseUrlB;
        settings["Weir:Admin:MockControl:Targets:b:Token"] = TokenB;
        return settings;
    }

    private Task<BudgetGateway> StartAsync(
        FakeProvider mock,
        Dictionary<string, string?>? settings = null,
        TimeProvider? clock = null,
        Action<IServiceCollection>? configureServices = null) =>
        BudgetGateway.StartAsync(
            postgres,
            new FakeProvider(),
            settings: settings ?? Settings(),
            clock: clock,
            configureServices: services =>
            {
                services.AddHttpClient(AdminChaos.ClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => mock)
                    .SetHandlerLifetime(Timeout.InfiniteTimeSpan);
                configureServices?.Invoke(services);
            });

    private static async Task<HttpResponseMessage> PostModeAsync(BudgetGateway gateway, string body)
    {
        using var admin = gateway.ClientWithKey(AdminKey);
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        return await admin.PostAsync("/admin/chaos/mode", content, CancellationToken);
    }

    /// <summary>
    /// Every span this process stops while it lives, rendered as name + tags + events. Spans of other tests running
    /// in parallel are included; the assertions only look for this test's secrets, which nothing else carries.
    /// </summary>
    private sealed class SpanRecorder : IDisposable
    {
        private readonly ConcurrentQueue<string> _texts = new();
        private readonly ActivityListener _listener;

        public SpanRecorder()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = _ => true,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity =>
                {
                    var text = new StringBuilder().Append(activity.DisplayName).Append('\n');
                    foreach (var tag in activity.TagObjects)
                    {
                        text.Append(tag.Key).Append('=').Append(tag.Value).Append('\n');
                    }

                    foreach (var activityEvent in activity.Events)
                    {
                        text.Append(activityEvent.Name).Append('\n');
                        foreach (var tag in activityEvent.Tags)
                        {
                            text.Append(tag.Key).Append('=').Append(tag.Value).Append('\n');
                        }
                    }

                    _texts.Enqueue(text.ToString());
                },
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public IReadOnlyList<string> Texts => [.. _texts];

        public void Dispose() => _listener.Dispose();
    }
}
