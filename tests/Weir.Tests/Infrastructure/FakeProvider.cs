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
/// with the scripted response (CLAUDE.md: never call real providers from tests).
/// </summary>
public sealed class FakeProvider : HttpMessageHandler
{
    private readonly ConcurrentQueue<RecordedRequest> _requests = new();
    private volatile Func<RecordedRequest, CancellationToken, Task<HttpResponseMessage>> _respond =
        (_, _) => Task.FromResult(Json(HttpStatusCode.OK, """{"ok":true}"""));

    public IReadOnlyList<RecordedRequest> Requests => [.. _requests];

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

    public FakeProvider Throw(Exception exception) => RespondWith(_ => throw exception);

    public static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var headers = request.Headers
            .Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
            .ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase);
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        var recorded = new RecordedRequest(request.Method, request.RequestUri, headers, body);
        _requests.Enqueue(recorded);
        return await _respond(recorded, cancellationToken);
    }
}
