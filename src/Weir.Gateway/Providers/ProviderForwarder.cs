using System.Net;
using System.Net.Http.Headers;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Polly.CircuitBreaker;
using Polly.Registry;
using Weir.Gateway.Routing;

namespace Weir.Gateway.Providers;

/// <summary>
/// A provider's response. <see cref="Body"/> is kept as bytes so it can be returned unchanged; null when it couldn't
/// be read (larger than <c>MaxResponseBodyBytes</c>, or the read failed).
/// </summary>
public sealed record UpstreamResponse(int StatusCode, string? ContentType, RetryConditionHeaderValue? RetryAfter, byte[]? Body);

/// <summary>How one attempt ended, as far as the transport knows.</summary>
public enum AttemptOutcome
{
    /// <summary>A status arrived; see <see cref="AttemptResult.Response"/>.</summary>
    Responded,

    /// <summary>No status: the connection failed or was reset, or the response was unreadable.</summary>
    NoResponse,

    /// <summary>The caller's token fired (the client left or the deadline expired); whatever the transport made of it.</summary>
    Cancelled,

    /// <summary>The provider's circuit is open: no call was made.</summary>
    Skipped,
}

/// <param name="RequestSent">The request body was handed to the transport in full (ADR-0003).</param>
/// <param name="TimedOut">The attempt's own timeout (<c>Weir:Timeouts:AttemptSeconds</c>) fired.</param>
/// <param name="Error">Why there is no response, or why its body couldn't be read; for logs only.</param>
public sealed record AttemptResult(
    AttemptOutcome Outcome, bool RequestSent, UpstreamResponse? Response = null, bool TimedOut = false, Exception? Error = null)
{
    /// <summary>
    /// Why a response has no body: its read failed (an <see cref="Error"/>, the attempt timeout included) or it was
    /// too large. Null when there is a body, or no response.
    /// </summary>
    public ResponseBody? MissingBody => Response is { Body: null }
        ? Error is null ? ResponseBody.TooLarge : ResponseBody.ReadFailed
        : null;
}

/// <summary>
/// One attempt against one target. Created by <see cref="ProviderForwarder.Prepare"/>; knows whether its body was
/// sent, so whoever ends the attempt (even with an exception) can tell whether the provider may have billed.
/// </summary>
public sealed class UpstreamAttempt
{
    internal UpstreamAttempt(RouteTarget target, byte[] body)
    {
        Target = target;
        Content = new SentTrackingContent(body);
    }

    public RouteTarget Target { get; }

    /// <summary>The request body was handed to the transport in full. It doesn't prove the provider received it.</summary>
    public bool RequestSent => Content.Sent;

    internal SentTrackingContent Content { get; }
}

/// <summary>Sends chat-completion attempts (ADR-0001).</summary>
public sealed class ProviderForwarder(
    IHttpClientFactory clientFactory,
    IOptions<GatewayOptions> options,
    TimeProvider timeProvider,
    ResiliencePipelineProvider<string> pipelines)
{
    // The default encoder escapes HTML-sensitive and non-ASCII characters as \uXXXX: up to 6 bytes for 1, so a 4 MiB
    // body of '<' became a 24 MiB upstream payload. The body is JSON for an API, never HTML, so nothing needs escaping
    // beyond what JSON itself requires (SPEC §12).
    private static readonly JsonSerializerOptions UpstreamJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Rewrites <c>model</c> to the target's model id and serializes the body for one attempt.</summary>
    public UpstreamAttempt Prepare(RouteTarget target, JsonObject body)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(body);
        body["model"] = target.Model;
        return new UpstreamAttempt(target, Serialize(body));
    }

    /// <summary>The bytes an attempt sends: compact JSON, non-ASCII text as raw UTF-8.</summary>
    public static byte[] Serialize(JsonObject body) => JsonSerializer.SerializeToUtf8Bytes(body, UpstreamJson);

    /// <summary>
    /// Posts the attempt to <c>chat/completions</c> with the provider's key; only allow-listed headers are sent
    /// (ADR-0001). The status is read before the body, and the body is read up to <c>MaxResponseBodyBytes</c> and no
    /// further (SPEC §5.1). The whole call runs under the attempt timeout (<c>Weir:Timeouts:AttemptSeconds</c>): a
    /// timeout before the status is a failure without a response, a timeout while reading the body leaves the response
    /// without one. Transport failures, timeouts and cancellation come back as a result, never as an exception: an
    /// exception means a bug in Weir.
    /// </summary>
    /// <remarks>
    /// Runs inside the provider's circuit breaker: while it is open the call is skipped (<see cref="AttemptOutcome.Skipped"/>).
    /// </remarks>
    /// <param name="cancellationToken">The caller's: the client left or the overall deadline expired.</param>
    public async Task<AttemptResult> SendAsync(UpstreamAttempt attempt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        var pipeline = pipelines.GetPipeline<AttemptResult>(ProviderClients.PipelineKey(attempt.Target.Provider));
        try
        {
            return await pipeline.ExecuteAsync(
                async (state, token) => await state.Forwarder.SendOnceAsync(state.Attempt, token),
                (Forwarder: this, Attempt: attempt),
                cancellationToken);
        }
        catch (BrokenCircuitException)
        {
            // Includes a manually isolated circuit.
            return new AttemptResult(AttemptOutcome.Skipped, RequestSent: false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The token was already cancelled when the pipeline started: Polly throws without calling the attempt.
            return new AttemptResult(AttemptOutcome.Cancelled, attempt.RequestSent);
        }
    }

    /// <summary>
    /// A failure for the provider's circuit breaker, by SPEC §5.5's table: no response, or a status the table marks.
    /// The client leaving or the deadline expiring is not the provider's failure.
    /// </summary>
    public static bool IsBreakerFailure(AttemptResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.Outcome switch
        {
            AttemptOutcome.NoResponse => AttemptDecision.ForNoResponse(result.RequestSent).BreakerFailure,
            // A body's shape never decides a breaker failure; only whether and how it is missing.
            AttemptOutcome.Responded => AttemptDecision.ForResponse(
                result.Response!.StatusCode, result.MissingBody ?? ResponseBody.Other).BreakerFailure,
            _ => false,
        };
    }

    private async Task<AttemptResult> SendOnceAsync(UpstreamAttempt attempt, CancellationToken cancellationToken)
    {
        var target = attempt.Target;
        using var request = new HttpRequestMessage(HttpMethod.Post, "chat/completions") { Content = attempt.Content };
        var apiKey = options.Value.Providers[target.Provider].ApiKey;
        if (!string.IsNullOrEmpty(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        var client = clientFactory.CreateClient(ProviderClients.ClientName(target.Provider));
        using var timeout = new CancellationTokenSource(options.Value.Timeouts.Attempt, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // Whatever HttpClient made of the cancellation (OperationCanceledException, IOException…).
            return new AttemptResult(AttemptOutcome.Cancelled, attempt.RequestSent);
        }
        catch (Exception exception) when (IsTransportFailure(exception))
        {
            return new AttemptResult(
                AttemptOutcome.NoResponse, attempt.RequestSent, TimedOut: timeout.IsCancellationRequested, Error: exception);
        }

        using (response)
        {
            byte[]? body = null;
            Exception? error = null;
            try
            {
                body = await ReadCappedAsync(response.Content, options.Value.MaxResponseBodyBytes, linked.Token);
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                return new AttemptResult(AttemptOutcome.Cancelled, attempt.RequestSent);
            }
            catch (Exception exception) when (IsTransportFailure(exception))
            {
                // The status arrived, so the attempt is classified by it; there is just no body to use (SPEC §5.1).
                error = exception;
            }

            var upstream = new UpstreamResponse(
                (int)response.StatusCode, response.Content.Headers.ContentType?.ToString(), response.Headers.RetryAfter, body);
            return new AttemptResult(
                AttemptOutcome.Responded, attempt.RequestSent, upstream, TimedOut: timeout.IsCancellationRequested, Error: error);
        }
    }

    /// <summary>The body, or null when it is larger than <paramref name="limit"/>; never buffers more than limit + 1 bytes.</summary>
    private static async Task<byte[]?> ReadCappedAsync(HttpContent content, long limit, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > limit)
        {
            return null;
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > limit)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// Connection errors, resets, corrupt (e.g. bad gzip) responses, and cancellations that didn't come from the
    /// caller (the attempt timeout): the provider or the network failed, not Weir.
    /// </summary>
    private static bool IsTransportFailure(Exception exception) =>
        exception is HttpRequestException or IOException or InvalidDataException or OperationCanceledException;
}

/// <summary>
/// The request body, recording when it was handed to the transport in full: the line ADR-0003 draws between "the
/// provider can't have billed" and "it may have".
/// </summary>
internal sealed class SentTrackingContent : HttpContent
{
    private static readonly MediaTypeHeaderValue Json = new("application/json");

    private readonly byte[] _body;
    private volatile bool _sent;

    public SentTrackingContent(byte[] body)
    {
        _body = body;
        Headers.ContentType = Json;
    }

    public bool Sent => _sent;

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        await stream.WriteAsync(_body, cancellationToken);
        _sent = true;
    }

    protected override void SerializeToStream(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        stream.Write(_body);
        _sent = true;
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _body.Length;
        return true;
    }
}
