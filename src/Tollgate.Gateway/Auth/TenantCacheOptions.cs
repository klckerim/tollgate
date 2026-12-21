namespace Tollgate.Gateway.Auth;

/// <summary><c>Tollgate:TenantCache</c> (SPEC §5.2).</summary>
public sealed class TenantCacheOptions
{
    public const string SectionName = "Tollgate:TenantCache";

    /// <summary>How long a valid tenant is cached; a deactivated key keeps working for up to this long.</summary>
    public int TtlSeconds { get; set; } = 60;

    /// <summary>How long an unknown or inactive key is cached as unknown.</summary>
    public int NegativeTtlSeconds { get; set; } = 10;

    /// <summary>Most unknown keys cached at once; beyond it, lookups go to the database.</summary>
    public int NegativeSizeLimit { get; set; } = 10_000;

    /// <summary>
    /// Longest a tenant lookup may wait for the database before the request fails closed with a 503, so a flood of
    /// cache misses can't hold requests (and pooled connections) for the full command timeout.
    /// </summary>
    public double LookupTimeoutSeconds { get; set; } = 2;
}
