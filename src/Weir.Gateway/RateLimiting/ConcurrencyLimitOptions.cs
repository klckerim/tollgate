namespace Weir.Gateway.RateLimiting;

/// <summary>
/// <c>Weir:ConcurrencyLimit</c> (SPEC §5.3): how many chat completions the instance handles at once, across all
/// tenants. It bounds memory: each request in flight can buffer up to <c>MaxRequestBodyBytes</c> and
/// <c>MaxResponseBodyBytes</c> (SPEC §12).
/// </summary>
public sealed class ConcurrencyLimitOptions
{
    public const string SectionName = "Weir:ConcurrencyLimit";

    public int MaxRequests { get; set; } = 32;
}
