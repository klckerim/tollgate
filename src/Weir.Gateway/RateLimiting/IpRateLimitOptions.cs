namespace Weir.Gateway.RateLimiting;

/// <summary><c>Weir:IpRateLimit</c> (SPEC §5.3): the per-IP limit applied to <c>/v1/*</c> before authentication.</summary>
public sealed class IpRateLimitOptions
{
    public const string SectionName = "Weir:IpRateLimit";

    /// <summary>Well above a single tenant's RPM: it bounds abuse, not normal traffic.</summary>
    public int PermitsPerMinute { get; set; } = 300;
}
