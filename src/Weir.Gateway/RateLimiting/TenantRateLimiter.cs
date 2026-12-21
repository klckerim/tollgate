using System.Threading.RateLimiting;
using Weir.Gateway.Auth;

namespace Weir.Gateway.RateLimiting;

/// <summary>
/// Per-tenant token bucket sized from <c>rpm_limit</c> (SPEC §5.3). A partition keeps the limit it was created with;
/// the BCL drops idle partitions, so a changed limit applies after a restart or once the tenant has been idle.
/// In memory: correct only with a single replica.
/// </summary>
public sealed class TenantRateLimiter : IDisposable
{
    private readonly PartitionedRateLimiter<AuthenticatedTenant> _limiter =
        PartitionedRateLimiter.Create<AuthenticatedTenant, Guid>(tenant =>
            RateLimitPartition.GetTokenBucketLimiter(tenant.Id, _ => TokenBuckets.PerMinute(tenant.RpmLimit)));

    public RateLimitLease Acquire(AuthenticatedTenant tenant) => _limiter.AttemptAcquire(tenant);

    public void Dispose() => _limiter.Dispose();
}
