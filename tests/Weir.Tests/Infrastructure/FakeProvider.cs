using System.Collections.Concurrent;
using System.Net;
using System.Text;

namespace Weir.Tests.Infrastructure;

/// <summary>A request as the provider saw it.</summary>
public sealed record RecordedRequest(
    HttpMethod Method,
    Uri? Uri,
    IReadOnlyDictionary<string, string> Headers,
    string Body);

/// <summary>
/// An in-process provider: the primary handler of a provider's named HttpClient. Records every request and answers
/// with the scripted response (CLAUDE.md: never call real providers from tests). By default it reads the request body
/// before answering, so the gateway sees the body as sent (ADR-0003); <see cref="WithoutReadingBody"/> answers first,
/// like a connection that fails before the body goes out.
/// </summary>
public sealed class FakeProvider : HttpMessageHandler
{
    private readonly ConcurrentQueue<RecordedRequest> _requests = new();
    private volatile Func<RecordedRequest, CancellationToken, Task<HttpResponseMessage>> _respond =
        (_, _) => Task.FromResult(Json(HttpStatusCode.OK, """{"ok":true}"""));

    private volatile bool _readsBody = true;
    private int _cancelledCalls;

    public IReadOnlyList<RecordedRequest> Requests => [.. _requests];

    /// <summary>Calls with a token that was cancelled while the fake was answering: the gateway gave up on them.</summary>
    public int CancelledCalls => _cancelledCalls;

    /// <summary>Answers without reading the request body: the gateway never hands it to the transport in full.</summary>
    public FakeProvider WithoutReadingBody()
    {
        _readsBody = false;
        return this;
    }

    public FakeProvider RespondWith(Func<RecordedRequest, HttpResponseMessage> respond) =>
        RespondWith((request, _) => Task.FromResult(respond(request)));

    /// <summary>Answers asynchronously; the token is the one the gateway's HttpClient passed (cancelled with the call).</summary>
    public FakeProvider RespondWith(Func<RecordedRequest, CancellationToken, Task<HttpResponseMessage>> respond)
    {
        _respond = respond;
        return this;
    }

    public FakeProvider RespondWith(HttpStatusCode status, string body, string contentType = "application/json") =>
        RespondWith(_ => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, contentType) });

    /// <summary>Fails the call after the body was read (unless <see cref="WithoutReadingBody"/>).</summary>
    public FakeProvider Throw(Exception exception) => RespondWith(_ => throw exception);

    /// <summary>Waits until the gateway cancels the call; <paramref name="called"/> completes once it arrived.</summary>
    public FakeProvider Hang(TaskCompletionSource? called = null) => RespondWith(async (_, token) =>
    {
        called?.TrySetResult();
        await Task.Delay(Timeout.Infinite, token);
        throw new InvalidOperationException("Unreachable: the delay only ends by cancellation.");
    });

    /// <summary>
    /// A response whose status and headers arrive but whose body doesn't: it stalls until the gateway gives up, or
    /// fails with <paramref name="error"/> (a reset mid-body).
    /// </summary>
    public static HttpResponseMessage BrokenBody(HttpStatusCode status, Exception? error = null)
    {
        var content = new StreamContent(new BrokenBodyStream(error));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        return new HttpResponseMessage(status) { Content = content };
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var headers = request.Headers
            .Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
            .ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase);
        var body = request.Content is null || !_readsBody
            ? string.Empty
            : await request.Content.ReadAsStringAsync(cancellationToken);
        var recorded = new RecordedRequest(request.Method, request.RequestUri, headers, body);
        _requests.Enqueue(recorded);
        try
        {
            return await _respond(recorded, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Interlocked.Increment(ref _cancelledCalls);
            throw;
        }
    }
}
