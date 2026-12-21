using System.Text.Json;
using Tollgate.Gateway.Providers;
using Tollgate.Gateway.Routing;

namespace Tollgate.Gateway.Endpoints;

/// <summary>
/// Returns a provider's response to the client: its status and body unchanged, only allow-listed provider headers
/// (<c>Content-Type</c>, and <c>Retry-After</c> on a 4xx), plus the <c>x-tollgate-*</c> headers (SPEC §5.1).
/// </summary>
public sealed class UpstreamResult(UpstreamResponse upstream, RouteTarget target, int attempts) : IResult
{
    public async Task ExecuteAsync(HttpContext context)
    {
        var response = context.Response;
        response.StatusCode = upstream.StatusCode;
        response.Headers["x-tollgate-provider"] = target.Provider;
        response.Headers["x-tollgate-model"] = target.Model;
        response.Headers["x-tollgate-attempts"] = attempts.ToString(System.Globalization.CultureInfo.InvariantCulture);

        if (upstream.StatusCode is >= 400 and < 500)
        {
            if (upstream.RetryAfter is not null)
            {
                response.Headers.RetryAfter = upstream.RetryAfter.ToString();
            }

            if (!IsJson(upstream.Body))
            {
                // The provider's text can't be passed as-is in an OpenAI-shaped API; it isn't logged either.
                await OpenAiErrors.WriteAsync(
                    context, upstream.StatusCode, "invalid_request_error", "upstream_client_error",
                    $"The provider rejected the request with status {upstream.StatusCode}.");
                return;
            }
        }

        if (upstream.ContentType is not null)
        {
            response.ContentType = upstream.ContentType;
        }

        response.ContentLength = upstream.Body.Length;
        await response.Body.WriteAsync(upstream.Body, context.RequestAborted);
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
