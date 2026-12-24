using System.Globalization;
using System.Text.Json;
using Weir.Gateway.Providers;
using Weir.Gateway.Routing;

namespace Weir.Gateway.Endpoints;

/// <summary>
/// Returns a provider's response to the client: its status and body unchanged, only allow-listed provider headers
/// (<c>Content-Type</c>, and <c>Retry-After</c> on a 4xx), plus the <c>x-weir-*</c> headers (SPEC §5.1).
/// </summary>
/// <param name="budgetRemaining">
/// After settlement, for <c>x-weir-budget-remaining</c> on a 2xx; null when there is none (a 4xx, or a failed settle).
/// </param>
public sealed class UpstreamResult(UpstreamResponse upstream, RouteTarget target, int attempts, long? budgetRemaining) : IResult
{
    public async Task ExecuteAsync(HttpContext context)
    {
        // Only a response with a body is ever returned: the decision table falls back when there is none (SPEC §5.5).
        var body = upstream.Body ?? throw new InvalidOperationException("A provider response without a body can't be returned.");
        var response = context.Response;
        response.StatusCode = upstream.StatusCode;
        response.Headers["x-weir-provider"] = target.Provider;
        response.Headers["x-weir-model"] = target.Model;
        response.Headers["x-weir-attempts"] = attempts.ToString(CultureInfo.InvariantCulture);
        if (budgetRemaining is { } remaining && upstream.StatusCode is >= 200 and < 300)
        {
            response.Headers["x-weir-budget-remaining"] = remaining.ToString(CultureInfo.InvariantCulture);
        }

        if (upstream.StatusCode is >= 400 and < 500)
        {
            if (upstream.RetryAfter is not null)
            {
                response.Headers.RetryAfter = upstream.RetryAfter.ToString();
            }

            if (!IsJson(body))
            {
                // The provider's text can't be passed as-is in an OpenAI-shaped API; it isn't logged either.
                await OpenAiErrors.WriteAsync(
                    context, upstream.StatusCode, "invalid_request_error", ErrorCode.UpstreamClientError,
                    $"The provider rejected the request with status {upstream.StatusCode}.");
                return;
            }
        }

        if (upstream.ContentType is not null)
        {
            response.ContentType = upstream.ContentType;
        }

        response.ContentLength = body.Length;
        await response.Body.WriteAsync(body, context.RequestAborted);
    }

    private static bool IsJson(byte[] body)
    {
        try
        {
            using var _ = JsonDocument.Parse(body);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
