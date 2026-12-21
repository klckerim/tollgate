using System.Globalization;
using System.Threading.RateLimiting;
using Weir.Gateway.Endpoints;

namespace Weir.Gateway.RateLimiting;

/// <summary>The <c>429 rate_limited</c> answer of both limiters (SPEC §5.1, §5.3). No <c>request_log</c> row.</summary>
public static class RateLimitRejection
{
    public static Task WriteAsync(HttpContext context, RateLimitLease lease, TimeSpan fallbackRetryAfter)
    {
        var retryAfter = lease.TryGetMetadata(MetadataName.RetryAfter, out var fromLease) ? fromLease : fallbackRetryAfter;
        var seconds = Math.Max(1, (long)Math.Ceiling(retryAfter.TotalSeconds));
        context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        return OpenAiErrors.WriteAsync(
            context, StatusCodes.Status429TooManyRequests, "rate_limit_error", "rate_limited",
            "Rate limit exceeded. Retry after the number of seconds in the Retry-After header.");
    }
}
