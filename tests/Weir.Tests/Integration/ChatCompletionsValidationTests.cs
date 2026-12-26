using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>Acceptance criteria 2 and 3 (SPEC §7): alias checks and request validation.</summary>
public sealed class ChatCompletionsValidationTests(PostgresFixture postgres)
{
    private const string ValidMessages = """[{"role":"user","content":"hi"}]""";

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Unknown_alias_returns_404_model_not_found()
    {
        await using var gateway = await StartAsync();

        using var response = await gateway.PostAsync($$"""{"model":"nope","messages":{{ValidMessages}}}""");

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.NotFound, "not_found_error", "model_not_found");
        gateway.AssertNoUpstreamCalls();
    }

    [Fact]
    public async Task Alias_not_allowed_for_the_tenant_returns_403_model_not_allowed()
    {
        await using var gateway = await StartAsync(allowedAliases: ["fast"]);

        using var response = await gateway.PostAsync($$"""{"model":"smart","messages":{{ValidMessages}}}""");

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.Forbidden, "permission_error", "model_not_allowed");
        gateway.AssertNoUpstreamCalls();
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("")]
    [InlineData("""[{"model":"fast"}]""")]
    [InlineData("""{"messages":[{"role":"user","content":"hi"}]}""")]
    [InlineData("""{"model":42,"messages":[{"role":"user","content":"hi"}]}""")]
    [InlineData("""{"model":"","messages":[{"role":"user","content":"hi"}]}""")]
    [InlineData("""{"model":"fast"}""")]
    [InlineData("""{"model":"fast","messages":"hi"}""")]
    [InlineData("""{"model":"fast","messages":[]}""")]
    [InlineData("""{"model":null,"messages":[{"role":"user","content":"hi"}]}""")]
    [InlineData("""{"model":"fast","model":"smart","messages":[{"role":"user","content":"hi"}]}""")]
    [InlineData("""{"model":"fast","messages":[{"role":"user","content":"hi"}],"stream":"true"}""")]
    [InlineData("""{"model":"fast","messages":[{"role":"user","content":"hi"}],"stream":1}""")]
    // Unpaired surrogate escapes are valid JSON grammar but no valid string: Weir can neither count nor forward them.
    [InlineData("""{"model":"fast","messages":[{"role":"user","content":"a\ud800b"}]}""")]
    [InlineData("""{"model":"fast","messages":[{"role":"user","content":[{"type":"image_url","image_url":{"url":"\udc00"}}]}]}""")]
    [InlineData("""{"model":"fast","messages":[{"role":"user","content":"hi"}],"tools":[{"\ud83d":1}]}""")]
    public async Task Malformed_request_returns_400_invalid_request(string body)
    {
        await using var gateway = await StartAsync();

        using var response = await gateway.PostAsync(body);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadRequest, "invalid_request_error", "invalid_request");
        gateway.AssertNoUpstreamCalls();
    }

    [Theory]
    [InlineData("max_tokens", "0")]
    [InlineData("max_tokens", "-5")]
    [InlineData("max_tokens", "100000.0")]
    [InlineData("max_tokens", "1e5")]
    [InlineData("max_tokens", "\"100000\"")]
    [InlineData("max_tokens", "true")]
    [InlineData("max_tokens", "9223372036854775808")]
    [InlineData("max_completion_tokens", "100.5")]
    [InlineData("max_completion_tokens", "0")]
    [InlineData("n", "0")]
    [InlineData("n", "-1")]
    [InlineData("n", "2.5")]
    [InlineData("n", "\"2\"")]
    public async Task Invalid_completion_limit_or_n_returns_400_invalid_request(string field, string value)
    {
        await using var gateway = await StartAsync();

        using var response = await gateway.PostAsync($$"""{"model":"fast","messages":{{ValidMessages}},"{{field}}":{{value}}}""");

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadRequest, "invalid_request_error", "invalid_request");
        gateway.AssertNoUpstreamCalls();
    }

    [Fact]
    public async Task Invalid_max_tokens_is_rejected_even_when_max_completion_tokens_is_valid()
    {
        await using var gateway = await StartAsync();

        // A provider that reads max_tokens would honour a limit nobody reserved for.
        using var response = await gateway.PostAsync(
            $$"""{"model":"fast","messages":{{ValidMessages}},"max_completion_tokens":100,"max_tokens":1e5}""");

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadRequest, "invalid_request_error", "invalid_request");
        gateway.AssertNoUpstreamCalls();
    }

    [Theory]
    [InlineData(""","messages":[{"role":"user","content":"\ud83d\ude00 \u00e7\n"}]""")]
    [InlineData(""","messages":[{"role":"user","content":"hi"}],"tools":[{"type":"function","function":{"\ud83d\ude00":"\"quoted\""}}]""")]
    public async Task Escaped_surrogate_pairs_pass_validation(string fields)
    {
        await using var gateway = await StartAsync();

        using var response = await gateway.PostAsync($$"""{"model":"fast"{{fields}}}""");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData(""","max_tokens":null,"max_completion_tokens":null,"n":null""")]
    [InlineData(""","max_tokens":100,"max_completion_tokens":50,"n":3""")]
    public async Task Null_or_positive_integer_limits_pass_validation(string limits)
    {
        await using var gateway = await StartAsync();

        using var response = await gateway.PostAsync($$"""{"model":"fast","messages":{{ValidMessages}}{{limits}}}""");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Streaming_request_returns_400_stream_not_supported()
    {
        await using var gateway = await StartAsync();

        using var response = await gateway.PostAsync($$"""{"model":"fast","messages":{{ValidMessages}},"stream":true}""");

        await OpenAiErrorAssert.HasErrorAsync(
            response, HttpStatusCode.BadRequest, "invalid_request_error", "stream_not_supported");
    }

    [Theory]
    [InlineData("false")]
    [InlineData("null")]
    public async Task Stream_false_or_null_passes_validation(string stream)
    {
        await using var gateway = await StartAsync();

        using var response = await gateway.PostAsync($$"""{"model":"fast","messages":{{ValidMessages}},"stream":{{stream}}}""");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Body_over_the_limit_returns_413_payload_too_large(bool chunked)
    {
        await using var gateway = await StartAsync(maxBodyBytes: 1_000);
        var body = $$"""{"model":"fast","messages":[{"role":"user","content":"{{new string('x', 2_000)}}"}]}""";

        using var response = await gateway.PostAsync(body, chunked);

        await OpenAiErrorAssert.HasErrorAsync(
            response, HttpStatusCode.RequestEntityTooLarge, "invalid_request_error", "payload_too_large");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Body_at_the_limit_is_accepted(bool chunked)
    {
        var body = $$"""{"model":"fast","messages":{{ValidMessages}}}""";
        await using var gateway = await StartAsync(maxBodyBytes: Encoding.UTF8.GetByteCount(body));

        using var response = await gateway.PostAsync(body, chunked);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Body_with_more_json_values_than_the_limit_returns_400_with_a_log_row_and_no_reservation()
    {
        var primary = new FakeProvider();
        var settings = BudgetGateway.Settings();
        settings["Weir:MaxRequestJsonValues"] = "20";
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary, settings: settings);
        var messages = string.Join(",", Enumerable.Repeat("""{"role":"user","content":"hi"}""", 10));

        using var response = await gateway.PostAsync($$"""{"model":"fast","messages":[{{messages}}]}""");

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadRequest, "invalid_request_error", "invalid_request");
        Assert.Empty(primary.Requests);
        Assert.Null(await gateway.FindUsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal("invalid_request", row.ErrorCode);
        Assert.Null(row.Alias);
    }

    private async Task<Gateway> StartAsync(string[]? allowedAliases = null, long? maxBodyBytes = null)
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        var key = await TestTenants.CreateAsync(connectionString, "demo", allowedAliases ?? ["fast", "writer"], CancellationToken);
        var settings = TestSettings.Gateway();
        if (maxBodyBytes is not null)
        {
            settings["Weir:MaxRequestBodyBytes"] = maxBodyBytes.Value.ToString(CultureInfo.InvariantCulture);
        }

        // Valid requests are forwarded: answer them in-process, never over the network.
        var providers = new Dictionary<string, FakeProvider> { ["primary"] = new(), ["secondary"] = new() };
        var app = new WeirAppFactory(connectionString, settings, providers: providers);
        return new Gateway(app, AuthenticationTests.ClientWithKey(app, key), providers.Values);
    }

    private sealed class Gateway(WeirAppFactory app, HttpClient client, IEnumerable<FakeProvider> providers)
        : IAsyncDisposable
    {
        public void AssertNoUpstreamCalls() => Assert.All(providers, provider => Assert.Empty(provider.Requests));

        public async Task<HttpResponseMessage> PostAsync(string body, bool chunked = false)
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            using HttpContent content = chunked ? new UnknownLengthContent(bytes) : new ByteArrayContent(bytes);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            return await client.PostAsync("/v1/chat/completions", content, CancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.DisposeAsync();
        }
    }

    /// <summary>A body without Content-Length, sent chunked.</summary>
    private sealed class UnknownLengthContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(bytes).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
