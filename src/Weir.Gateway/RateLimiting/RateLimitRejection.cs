using System.Globalization;
using System.Threading.RateLimiting;
using Weir.Gateway.Endpoints;
using Weir.Gateway.Usage;

namespace Weir.Gateway.RateLimiting;

/// <summary>The <c>429 rate_limited</c> answer of both limiters (SPEC §5.1, §5.3). No <c>request_log</c> row.</summary>
public static class RateLimitRejection
{
    /// <summary>The error code of both limiters, and the per-tenant limiter's outcome.</summary>
    public const string RateLimited = "rate_limited";

    /// <summary><paramref name="outcome"/> tells the limiters apart in metrics; the client sees the same answer.</summary>
    public static async Task WriteAsync(HttpContext context, RateLimitLease lease, TimeSpan fallbackRetryAfter, string outcome)
    {
        var retryAfter = lease.TryGetMetadata(MetadataName.RetryAfter, out var fromLease) ? fromLease : fallbackRetryAfter;
        var seconds = Math.Max(1, (long)Math.Ceiling(retryAfter.TotalSeconds));
        context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        // WriteAsync names the error code as the outcome before it writes; the limiter's own outcome replaces it before
        // the write is awaited, so it holds even if the client is gone by then.
        var write = OpenAiErrors.WriteAsync(
            context, StatusCodes.Status429TooManyRequests, "rate_limit_error", RateLimited,
            "Rate limit exceeded. Retry after the number of seconds in the Retry-After header.");
        context.SetOutcome(outcome);
        await write;
    }
}
