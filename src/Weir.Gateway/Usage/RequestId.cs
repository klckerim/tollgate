using System.Diagnostics;
using Weir.Gateway.Endpoints;

namespace Weir.Gateway.Usage;

/// <summary>
/// The request id of a <c>/v1/*</c> request: its W3C trace id (SPEC §5.1). Sent as <c>x-weir-request-id</c> on every
/// <c>/v1/*</c> response, errors included, and stored in the request's <c>request_log</c> row, so a response, its log
/// row and its trace can be matched.
/// </summary>
public static class RequestId
{
    public const string HeaderName = "x-weir-request-id";

    /// <summary>The request's id, or null outside <c>/v1/*</c> (or before <see cref="UseRequestId"/> ran).</summary>
    public static string? GetRequestId(this HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Features.Get<Feature>()?.Value;
    }

    /// <summary>
    /// Place it first, so every response that a later middleware writes (the limiters' 429s, the error handler's 500)
    /// carries the header. It is set when the response starts, which survives an error handler clearing the headers.
    /// </summary>
    public static IApplicationBuilder UseRequestId(this IApplicationBuilder app) => app.Use((context, next) =>
    {
        if (!V1Endpoints.IsV1Path(context.Request.Path))
        {
            return next(context);
        }

        // ASP.NET Core's request activity. It is always there while tracing is configured (ServiceDefaults); without
        // it the id is a fresh random trace id that matches no trace, but still matches the log row.
        var id = (Activity.Current?.TraceId ?? ActivityTraceId.CreateRandom()).ToHexString();
        context.Features.Set(new Feature(id));
        context.Response.OnStarting(() =>
        {
            context.Response.Headers[HeaderName] = id;
            return Task.CompletedTask;
        });
        return next(context);
    });

    private sealed record Feature(string Value);
}
