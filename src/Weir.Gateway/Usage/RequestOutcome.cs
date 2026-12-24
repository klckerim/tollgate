using Weir.Gateway.Auth;
using Weir.Gateway.Endpoints;

namespace Weir.Gateway.Usage;

/// <summary>
/// How a <c>/v1/*</c> request ended, for <c>weir.requests</c> (SPEC §5.7). Set where the outcome is decided: the error
/// code an OpenAI-shaped error was written with, or the chat completion's log row (its <c>error_code</c>, or <c>ok</c>).
/// </summary>
public sealed class RequestOutcome
{
    public const string Ok = "ok";

    /// <summary>The per-IP limiter's rejection: the same body as a tenant's <c>rate_limited</c>, its own outcome.</summary>
    public const string IpRateLimited = "ip_rate_limited";

    public string? Outcome { get; set; }

    /// <summary>The configured alias the request used; null where there is none (<c>/v1/models</c>, a rejection).</summary>
    public string? Alias { get; set; }
}

public static class RequestMetrics
{
    private static readonly string ClientDisconnected = ErrorCode.ClientDisconnected.Value;

    /// <summary>Records <paramref name="outcome"/> for the request, if it is one <c>weir.requests</c> counts.</summary>
    public static void SetOutcome(this HttpContext context, string outcome)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Features.Get<RequestOutcome>() is { } feature)
        {
            feature.Outcome = outcome;
        }
    }

    /// <summary>
    /// Counts every <c>/v1/*</c> request exactly once in <c>weir.requests</c>, including the ones without a log row
    /// (401, rate limited, <c>/v1/models</c>). Health probes are not counted. Place it before the error handler, so an
    /// unhandled exception is counted with the 500 it becomes.
    /// </summary>
    public static IApplicationBuilder UseRequestMetrics(this IApplicationBuilder app)
    {
        var metrics = app.ApplicationServices.GetRequiredService<WeirMetrics>();
        return app.Use(async (context, next) =>
        {
            if (!V1Endpoints.IsV1Path(context.Request.Path))
            {
                await next(context);
                return;
            }

            var outcome = new RequestOutcome();
            context.Features.Set(outcome);
            var failed = true;
            try
            {
                await next(context);
                failed = false;
            }
            finally
            {
                var tenant = context.Features.Get<AuthenticatedTenant>()?.Name;
                metrics.RequestCompleted(tenant, outcome.Alias, Resolve(context, outcome, failed));
            }
        });
    }

    /// <summary>
    /// A client that left before anything named an outcome (for example while its body was read) is
    /// <c>client_disconnected</c>, like the log's 499. An exception that escaped the error handler (the response had
    /// started) is <c>internal_error</c>, even after a billed success: the client didn't get the whole answer.
    /// </summary>
    private static string Resolve(HttpContext context, RequestOutcome outcome, bool failed)
    {
        if (outcome.Outcome is null && context.RequestAborted.IsCancellationRequested)
        {
            return ClientDisconnected;
        }

        if (failed)
        {
            return context.RequestAborted.IsCancellationRequested ? ClientDisconnected : ErrorCode.InternalError.Value;
        }

        return outcome.Outcome ?? FromStatus(context.Response.StatusCode);
    }

    /// <summary>For answers nothing named an outcome for, such as a 404 for an unknown <c>/v1</c> route.</summary>
    private static string FromStatus(int statusCode) => statusCode switch
    {
        < 400 => RequestOutcome.Ok,
        StatusCodes.Status404NotFound => "not_found",
        StatusCodes.Status405MethodNotAllowed => "method_not_allowed",
        >= 500 => ErrorCode.InternalError.Value,
        _ => "client_error",
    };
}
