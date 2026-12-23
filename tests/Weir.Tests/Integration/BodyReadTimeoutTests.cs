using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>
/// The chat completion body-read deadline and Kestrel's minimum body rate (SPEC §5.3): a body that comes too slowly
/// gets a 408 and frees its concurrency slot.
/// </summary>
public sealed class BodyReadTimeoutTests(PostgresFixture postgres)
{
    private const string CompletionBody = """
        {"id":"chatcmpl-1","object":"chat.completion","choices":[],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}
        """;

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Body_not_received_before_the_deadline_returns_408_with_a_log_row_and_frees_the_slot()
    {
        var primary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        var clock = new FakeTimeProvider(BudgetGateway.Now);
        var body = new SlowBody("""{"model":"fast","messages":""");
        await using var gateway = await BudgetGateway.StartAsync(
            postgres, primary, settings: Settings(bodyReadSeconds: "15", maxRequests: 1), clock: clock,
            configureServices: body.ReplaceTheFirstRequestBody);

        var post = gateway.PostAsync();
        await body.Stalled.WaitAsync(BudgetGateway.WaitLimit, CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(15));
        using var response = await post.WaitAsync(BudgetGateway.WaitLimit, CancellationToken);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.RequestTimeout, "invalid_request_error", "request_timeout");
        Assert.True(response.Headers.ConnectionClose, "The rest of the body is not drained: the connection is closed.");
        Assert.Empty(primary.Requests);
        Assert.Null(await gateway.FindUsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(408, row.StatusCode);
        Assert.Equal("request_timeout", row.ErrorCode);
        // The only slot was the stalled request's; the next request (with an ordinary body) gets it.
        using var next = await gateway.WaitForNonOverloadedAsync();
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
    }

    [Fact]
    public async Task Body_that_arrives_slowly_but_before_the_deadline_is_accepted()
    {
        var primary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        var clock = new FakeTimeProvider(BudgetGateway.Now);
        var body = new SlowBody("""{"model":"fast",""", rest: "\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}");
        await using var gateway = await BudgetGateway.StartAsync(
            postgres, primary, settings: Settings(bodyReadSeconds: "15", maxRequests: 1), clock: clock,
            configureServices: body.ReplaceTheFirstRequestBody);

        var post = gateway.PostAsync();
        await body.Stalled.WaitAsync(BudgetGateway.WaitLimit, CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(14));
        body.SendTheRest();
        using var response = await post.WaitAsync(BudgetGateway.WaitLimit, CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single(primary.Requests);
    }

    [Fact]
    public async Task Kestrel_rejecting_a_too_slow_body_returns_408_not_500()
    {
        // Kestrel's minimum data rate fails the read with BadHttpRequestException(408); the test server has no Kestrel,
        // so a body stream that fails the same way stands in for it.
        var primary = new FakeProvider();
        await using var gateway = await BudgetGateway.StartAsync(
            postgres, primary, settings: Settings(bodyReadSeconds: "15", maxRequests: 1),
            configureServices: services => services.AddSingleton<IStartupFilter>(new BodyStartupFilter(_ => new TooSlowBodyStream())));

        using var response = await gateway.PostAsync();

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.RequestTimeout, "invalid_request_error", "request_timeout");
        Assert.True(response.Headers.ConnectionClose, "The rest of the body is not drained: the connection is closed.");
        Assert.Empty(primary.Requests);
        Assert.Equal("request_timeout", Assert.Single(await gateway.LogRowsAsync()).ErrorCode);
    }

    [Fact]
    public async Task Kestrel_minimum_body_rate_comes_from_configuration()
    {
        await using var gateway = await BudgetGateway.StartAsync(postgres, new FakeProvider(), settings: Settings(bodyReadSeconds: "15", maxRequests: 1, minBytesPerSecond: "1234"));

        var rate = gateway.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value.Limits.MinRequestBodyDataRate;

        Assert.NotNull(rate);
        Assert.Equal(1234, rate.BytesPerSecond);
        Assert.Equal(TimeSpan.FromSeconds(5), rate.GracePeriod);
    }

    private static Dictionary<string, string?> Settings(string bodyReadSeconds, int maxRequests, string? minBytesPerSecond = null)
    {
        var settings = BudgetGateway.Settings();
        settings["Weir:Timeouts:BodyReadSeconds"] = bodyReadSeconds;
        settings["Weir:ConcurrencyLimit:MaxRequests"] = maxRequests.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (minBytesPerSecond is not null)
        {
            settings["Weir:Timeouts:MinRequestBodyBytesPerSecond"] = minBytesPerSecond;
        }

        return settings;
    }

    /// <summary>
    /// Stands in for Kestrel's request body stream on the first chat completion: returns <c>first</c>, then stalls
    /// (signalling <see cref="Stalled"/>) until the read is cancelled or <see cref="SendTheRest"/> is called. Replacing
    /// the body stream is deliberate: with the test server, a request whose HttpContent stalled never reached the
    /// handler (observed 2026-12-23), so a stalled client can't be simulated from the client side.
    /// </summary>
    private sealed class SlowBody(string first, string? rest = null)
    {
        private readonly TaskCompletionSource _stalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _rest = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _used;

        public string First { get; } = first;

        public string? Rest { get; } = rest;

        public Task Stalled => _stalled.Task;

        public void SendTheRest() => _rest.TrySetResult();

        public void ReplaceTheFirstRequestBody(IServiceCollection services) =>
            services.AddSingleton<IStartupFilter>(new BodyStartupFilter(context =>
                context.Request.Path == "/v1/chat/completions" && Interlocked.Exchange(ref _used, 1) == 0
                    ? new Stream(this)
                    : null));

        private sealed class Stream(SlowBody body) : ReadOnlyStream
        {
            private int _part;

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                switch (_part++)
                {
                    case 0:
                        return Encoding.UTF8.GetBytes(body.First, buffer.Span);
                    case 1:
                        body._stalled.TrySetResult();
                        await body._rest.Task.WaitAsync(cancellationToken);
                        return body.Rest is null ? 0 : Encoding.UTF8.GetBytes(body.Rest, buffer.Span);
                    default:
                        return 0;
                }
            }
        }
    }

    /// <summary>Replaces the request body with the stream <c>replace</c> returns, where it returns one.</summary>
    private sealed class BodyStartupFilter(Func<HttpContext, Stream?> replace) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                if (replace(context) is { } body)
                {
                    context.Request.Body = body;
                }

                return nextMiddleware(context);
            });
            next(app);
        };
    }

    private abstract class ReadOnlyStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Fails like Kestrel's body stream when the client sends slower than <c>MinRequestBodyDataRate</c>.</summary>
    private sealed class TooSlowBodyStream : ReadOnlyStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new Microsoft.AspNetCore.Http.BadHttpRequestException(
                "Reading the request body timed out due to data arriving too slowly.", StatusCodes.Status408RequestTimeout);
    }
}
