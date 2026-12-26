using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Weir.Gateway.Providers;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>Acceptance criterion 4 (SPEC §7) and the response rules of SPEC §5.1, for a single target.</summary>
public sealed class ForwardingTests(PostgresFixture postgres)
{
    private const string CompletionBody = """{"id":"chatcmpl-1","object":"chat.completion","choices":[],"usage":{"prompt_tokens":3,"completion_tokens":5}}""";

    /// <summary>What may reach a provider (ADR-0001); Content-Length is set by HttpClient itself.</summary>
    private static readonly HashSet<string> AllowedUpstreamHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Type", "Content-Length", "Accept", "User-Agent", "Authorization", "traceparent", "tracestate",
    };

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Upstream_request_carries_the_provider_key_only_allow_listed_headers_and_the_rewritten_model()
    {
        var primary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await StartAsync(primary);
        const string ClientBody = """
            {"temperature":0.2,"messages":[{"role":"user","content":"héllo — 你好 \u2028"}],"model":"fast",
             "tools":[{"type":"function","function":{"name":"f","parameters":{}}}],"user":null,"max_tokens":50,
             "metadata":{"nested":[1,2,3],"precise":1.0,"exponent":1e3,"huge":123456789012345678901234567890}}
            """;
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent(ClientBody, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Cookie", "session=secret");
        request.Headers.Add("X-Forwarded-For", "203.0.113.7");
        request.Headers.Add("X-Custom", "from-client");
        request.Headers.Add("OpenAI-Organization", "org-client");

        using var response = await gateway.Client.SendAsync(request, CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var upstream = Assert.Single(primary.Requests);
        Assert.Equal(HttpMethod.Post, upstream.Method);
        Assert.Equal($"{TestSettings.PrimaryBaseUrl}/chat/completions", upstream.Uri?.AbsoluteUri);
        Assert.Equal("Bearer primary-provider-key", upstream.Headers["Authorization"]);
        Assert.All(upstream.Headers.Keys, name => Assert.Contains(name, AllowedUpstreamHeaders));
        Assert.DoesNotContain(gateway.Key, string.Join("\n", upstream.Headers.Values) + upstream.Body, StringComparison.Ordinal);
        Assert.StartsWith("application/json", upstream.Headers["Content-Type"], StringComparison.Ordinal);
        Assert.StartsWith("Weir/", upstream.Headers["User-Agent"], StringComparison.Ordinal);

        var expected = JsonNode.Parse(ClientBody)!.AsObject();
        expected["model"] = "primary-fast-model";
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(upstream.Body)), upstream.Body);
    }

    [Fact]
    public async Task Provider_response_is_returned_unchanged_with_weir_headers_and_only_allow_listed_provider_headers()
    {
        var primary = new FakeProvider().RespondWith(_ =>
        {
            var response = FakeProvider.Json(HttpStatusCode.OK, CompletionBody);
            response.Headers.Add("Set-Cookie", "provider=1");
            response.Headers.Add("x-ratelimit-remaining-requests", "99");
            response.Headers.Add("openai-organization", "provider-org");
            return response;
        });
        await using var gateway = await StartAsync(primary);

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(CompletionBody, await response.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("primary", Single(response, "x-weir-provider"));
        Assert.Equal("primary-fast-model", Single(response, "x-weir-model"));
        Assert.Equal("1", Single(response, "x-weir-attempts"));
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.False(response.Headers.Contains("x-ratelimit-remaining-requests"));
        Assert.False(response.Headers.Contains("openai-organization"));
    }

    [Fact]
    public async Task Provider_without_a_key_gets_no_authorization_header()
    {
        var primary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        var settings = TestSettings.Gateway();
        settings.Remove("Weir:Providers:primary:ApiKey");
        await using var gateway = await StartAsync(primary, settings);

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(Assert.Single(primary.Requests).Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task Provider_client_error_is_passed_through_with_retry_after_and_weir_headers()
    {
        const string ErrorBody = """{"error":{"message":"context too long","type":"invalid_request_error","code":"context_length_exceeded"}}""";
        var primary = new FakeProvider().RespondWith(_ =>
        {
            var response = FakeProvider.Json(HttpStatusCode.BadRequest, ErrorBody);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
            return response;
        });
        await using var gateway = await StartAsync(primary);

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(ErrorBody, await response.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal(TimeSpan.FromSeconds(7), response.Headers.RetryAfter?.Delta);
        Assert.Equal("primary", Single(response, "x-weir-provider"));
    }

    [Fact]
    public async Task Success_response_over_the_size_limit_returns_502_upstream_invalid_response()
    {
        // The status arrives first: a 2xx means the provider did the work, so no fallback (SPEC §5.1).
        var primary = new FakeProvider().RespondWith(HttpStatusCode.OK, $$"""{"padding":"{{new string('x', 4_000)}}"}""");
        var settings = TestSettings.Gateway();
        settings["Weir:MaxResponseBodyBytes"] = "1000";
        await using var gateway = await StartAsync(primary, settings);

        using var response = await gateway.PostAsync();

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_invalid_response");
        Assert.Empty(gateway.Secondary.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadRequest)] // nothing to pass through, so an attempt failure
    public async Task Failure_response_over_the_size_limit_falls_back(HttpStatusCode status)
    {
        var primary = new FakeProvider().RespondWith(status, $$"""{"padding":"{{new string('x', 4_000)}}"}""");
        var settings = TestSettings.Gateway();
        settings["Weir:MaxResponseBodyBytes"] = "1000";
        await using var gateway = await StartAsync(primary, settings);
        gateway.Secondary.RespondWith(HttpStatusCode.OK, """{"ok":true}""");

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("secondary", Single(response, "x-weir-provider"));
    }

    [Fact]
    public async Task Body_without_content_length_is_capped_while_reading()
    {
        var primary = new FakeProvider().RespondWith(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new UnknownLengthContent(Encoding.UTF8.GetBytes($$"""{"padding":"{{new string('x', 4_000)}}"}""")),
        });
        var settings = TestSettings.Gateway();
        settings["Weir:MaxResponseBodyBytes"] = "1000";
        await using var gateway = await StartAsync(primary, settings);

        using var response = await gateway.PostAsync();

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_invalid_response");
    }

    [Fact]
    public async Task Provider_client_error_that_is_not_json_is_wrapped_in_the_openai_shape()
    {
        var primary = new FakeProvider().RespondWith(HttpStatusCode.UnprocessableEntity, "bad things happened", "text/plain");
        await using var gateway = await StartAsync(primary);

        using var response = await gateway.PostAsync();

        await OpenAiErrorAssert.HasErrorAsync(
            response, HttpStatusCode.UnprocessableEntity, "invalid_request_error", "upstream_client_error");
        Assert.DoesNotContain("bad things", await response.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.PaymentRequired)] // our account's state is not the tenant's business
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.ProxyAuthenticationRequired)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Found)]
    public async Task Provider_failure_on_the_only_target_returns_502_upstream_unavailable(HttpStatusCode status)
    {
        var primary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody)
            .RespondWith(_ => new HttpResponseMessage(status) { Content = new StringContent("""{"error":"upstream secret detail"}""") });
        await using var gateway = await StartAsync(primary, model: "writer");

        using var response = await gateway.PostAsync("writer");

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_unavailable");
        Assert.DoesNotContain("upstream secret detail", await response.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
        Assert.Single(primary.Requests);
    }

    [Fact]
    public async Task Connection_failure_returns_502_upstream_unavailable()
    {
        var primary = new FakeProvider().WithoutReadingBody().Throw(new HttpRequestException("connection refused"));
        await using var gateway = await StartAsync(primary, model: "writer");

        using var response = await gateway.PostAsync("writer");

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_unavailable");
    }

    [Fact]
    public async Task Provider_clients_do_not_follow_redirects_have_no_client_timeout_and_decompress()
    {
        // The real handler, not a fake: the factory is built without test handlers.
        await using var app = new WeirAppFactory(WeirAppFactory.UnreachableDatabase, TestSettings.Gateway());
        var name = ProviderClients.ClientName("primary");

        using var handler = app.Services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(name);
        HttpMessageHandler? current = handler;
        while (current is DelegatingHandler delegating)
        {
            current = delegating.InnerHandler;
        }

        var sockets = Assert.IsType<SocketsHttpHandler>(current);
        Assert.False(sockets.AllowAutoRedirect);
        Assert.False(sockets.UseCookies);
        Assert.Equal(DecompressionMethods.All, sockets.AutomaticDecompression);
        using var client = app.Services.GetRequiredService<IHttpClientFactory>().CreateClient(name);
        Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);
        Assert.Equal($"{TestSettings.PrimaryBaseUrl}/", client.BaseAddress?.AbsoluteUri);
    }

    private static string Single(HttpResponseMessage response, string header) =>
        Assert.Single(response.Headers.GetValues(header));

    private async Task<Gateway> StartAsync(
        FakeProvider primary, Dictionary<string, string?>? settings = null, string model = "fast")
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        var key = await TestTenants.CreateAsync(connectionString, "demo", [model], CancellationToken);
        var secondary = new FakeProvider();
        var app = new WeirAppFactory(
            connectionString,
            settings ?? TestSettings.Gateway(),
            providers: new Dictionary<string, FakeProvider> { ["primary"] = primary, ["secondary"] = secondary });
        return new Gateway(app, AuthenticationTests.ClientWithKey(app, key), key, secondary);
    }

    private sealed class Gateway(WeirAppFactory app, HttpClient client, string key, FakeProvider secondary) : IAsyncDisposable
    {
        public HttpClient Client => client;

        public FakeProvider Secondary => secondary;

        public string Key => key;

        public Task<HttpResponseMessage> PostAsync(string model = "fast") =>
            client.PostAsync(
                "/v1/chat/completions",
                new StringContent($$"""{"model":"{{model}}","messages":[{"role":"user","content":"hi"}]}""", Encoding.UTF8, "application/json"),
                CancellationToken);

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.DisposeAsync();
        }
    }

    /// <summary>A body without <c>Content-Length</c>, as with chunked transfer encoding.</summary>
    private sealed class UnknownLengthContent(byte[] body) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            stream.WriteAsync(body).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
