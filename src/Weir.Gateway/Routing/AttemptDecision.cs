namespace Weir.Gateway.Routing;

/// <summary>What the request does after one upstream attempt (SPEC §5.5).</summary>
public enum AttemptAction
{
    /// <summary>Return the provider's response to the client: a 2xx JSON object, or a 4xx that blames the request.</summary>
    Return,

    /// <summary>Answer <c>502 upstream_invalid_response</c>; no fallback, the provider did the work (SPEC §5.1).</summary>
    ReturnInvalidResponse,

    /// <summary>Try the next target; when there is none, the request fails with <c>502 upstream_unavailable</c>.</summary>
    Fallback,

    /// <summary>The request ends without an answer from this attempt: the client left, the deadline expired, or Weir failed.</summary>
    Stop,
}

/// <summary>What happens to the attempt's reservation (SPEC §5.4, ADR-0003).</summary>
public enum AttemptBudget
{
    /// <summary>Settle the provider's reported usage (the estimate when it reported none).</summary>
    SettleUsage,

    /// <summary>The provider may have billed: settle at the estimate. Never released.</summary>
    SettleEstimate,

    /// <summary>The provider can't have billed. On a fallback the reservation carries over to the next target.</summary>
    Release,
}

/// <summary>The response body as far as the decision cares.</summary>
public enum ResponseBody
{
    JsonObject,

    /// <summary>Read in full, but not a JSON object.</summary>
    Other,

    /// <summary>Larger than <c>MaxResponseBodyBytes</c>: there is nothing to pass on.</summary>
    TooLarge,

    /// <summary>
    /// The read failed after the status arrived (reset, attempt timeout): nothing to pass on, and the provider
    /// stalled or broke off mid-response.
    /// </summary>
    ReadFailed,
}

/// <summary>
/// The decision table of SPEC §5.5 with the Budget column of ADR-0003, as pure logic. A response is classified by its
/// status, which arrives before the body; the body only matters for a 2xx (is it an answer?) and for a 4xx that would
/// be passed through (is there anything to pass?).
/// </summary>
/// <param name="BreakerFailure">Counts as a failure for the provider's circuit breaker.</param>
/// <param name="ProviderConfigError">Most likely our configuration's fault (key, model id, <c>BaseUrl</c>): logged as such.</param>
public readonly record struct AttemptDecision(
    AttemptAction Action, AttemptBudget Budget, bool BreakerFailure, bool ProviderConfigError)
{
    /// <summary>The provider answered with <paramref name="statusCode"/>.</summary>
    public static AttemptDecision ForResponse(int statusCode, ResponseBody body) => statusCode switch
    {
        >= 200 and < 300 when body == ResponseBody.JsonObject =>
            new(AttemptAction.Return, AttemptBudget.SettleUsage, BreakerFailure: false, ProviderConfigError: false),
        // Not an answer, but the provider did the work: another attempt could bill twice. A body that stalled or
        // broke off is the provider failing, so the breaker counts it; counting can't bill twice, it never retries.
        >= 200 and < 300 when body == ResponseBody.ReadFailed =>
            new(AttemptAction.ReturnInvalidResponse, AttemptBudget.SettleEstimate, BreakerFailure: true, ProviderConfigError: false),
        >= 200 and < 300 =>
            new(AttemptAction.ReturnInvalidResponse, AttemptBudget.SettleEstimate, BreakerFailure: false, ProviderConfigError: false),
        // Redirects aren't followed; most likely a wrong BaseUrl.
        >= 300 and < 400 =>
            new(AttemptAction.Fallback, AttemptBudget.Release, BreakerFailure: false, ProviderConfigError: true),
        // Provider-wide: a wrong, expired or unauthorized key (401, 403), our account out of credits (402), or a proxy
        // in front of the provider wanting credentials (407). Counted, so a broken account opens the breaker; never
        // passed through, it would show the provider's account state to a tenant.
        401 or 402 or 403 or 407 =>
            new(AttemptAction.Fallback, AttemptBudget.Release, BreakerFailure: true, ProviderConfigError: true),
        // Usually one alias's model id; counting it would let one bad id blackhole the provider's healthy models.
        404 =>
            new(AttemptAction.Fallback, AttemptBudget.Release, BreakerFailure: false, ProviderConfigError: true),
        408 or 429 =>
            new(AttemptAction.Fallback, AttemptBudget.Release, BreakerFailure: true, ProviderConfigError: false),
        // The request's fault, but a body we can't pass on leaves nothing to return (SPEC §5.1).
        >= 400 and < 500 when body is ResponseBody.TooLarge or ResponseBody.ReadFailed =>
            new(AttemptAction.Fallback, AttemptBudget.Release, BreakerFailure: false, ProviderConfigError: false),
        >= 400 and < 500 =>
            new(AttemptAction.Return, AttemptBudget.Release, BreakerFailure: false, ProviderConfigError: false),
        // 5xx, and any status HTTP doesn't define: the provider failed and said so.
        _ => new(AttemptAction.Fallback, AttemptBudget.Release, BreakerFailure: true, ProviderConfigError: false),
    };

    /// <summary>
    /// No status arrived: the connection failed, the attempt timed out, the connection was reset or the response was
    /// unreadable. Billed at the estimate once the request body was handed to the transport in full (ADR-0003).
    /// </summary>
    public static AttemptDecision ForNoResponse(bool requestSent) => new(
        AttemptAction.Fallback,
        requestSent ? AttemptBudget.SettleEstimate : AttemptBudget.Release,
        BreakerFailure: true,
        ProviderConfigError: false);

    /// <summary>
    /// Weir gave up on the attempt: the client left, the overall deadline expired, or a bug in Weir. Not the
    /// provider's failure, but it may have billed once the body was sent (ADR-0003).
    /// </summary>
    public static AttemptDecision ForAbandoned(bool requestSent) => new(
        AttemptAction.Stop,
        requestSent ? AttemptBudget.SettleEstimate : AttemptBudget.Release,
        BreakerFailure: false,
        ProviderConfigError: false);
}
