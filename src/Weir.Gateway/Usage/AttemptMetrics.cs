using Weir.Gateway.Providers;
using Weir.Gateway.Routing;

namespace Weir.Gateway.Usage;

/// <summary>The attribute values of the per-attempt metrics (SPEC §5.7, ADR-0004); pure, so they are unit-tested.</summary>
public static class AttemptMetrics
{
    /// <summary>
    /// <c>error.type</c> of <c>weir.upstream.duration</c>: null for an attempt that answered usefully, otherwise the
    /// provider's status code, or what went wrong without one.
    /// </summary>
    public static string? ErrorType(AttemptResult result, AttemptDecision? decision)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.Outcome switch
        {
            AttemptOutcome.Cancelled => "cancelled",
            AttemptOutcome.NoResponse => result.TimedOut ? "timeout" : "connection_failed",
            AttemptOutcome.Responded when decision?.Action == AttemptAction.ReturnInvalidResponse => "invalid_response",
            AttemptOutcome.Responded when result.Response is { StatusCode: >= 200 and < 300 } => null,
            // Only real HTTP status codes: a provider can send any three digits, and each would be a new series.
            AttemptOutcome.Responded when result.Response is { StatusCode: >= 100 and <= 599 } response =>
                response.StatusCode.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => "unknown",
        };
    }

    /// <summary><c>weir.fallback.reason</c>: why the request moved on from this target to the next.</summary>
    public static string FallbackReason(AttemptResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.Outcome switch
        {
            AttemptOutcome.Skipped => "circuit_open",
            AttemptOutcome.NoResponse => result.TimedOut ? "timeout" : "connection_failed",
            AttemptOutcome.Responded => result.Response?.StatusCode switch
            {
                429 => "rate_limited",
                408 => "timeout",
                >= 500 => "server_error",
                >= 400 => "client_error",
                >= 300 => "redirect",
                _ => "other",
            },
            _ => "other",
        };
    }
}
