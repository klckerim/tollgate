using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;

namespace Weir.Gateway.RateLimiting;

/// <summary>
/// Per-IP token bucket in front of authentication (SPEC §5.3): a rejected request never reaches the tenant cache or
/// the database. The client IP is the connection's remote address, which the forwarded-headers middleware has already
/// replaced when a trusted proxy sent one. In memory: correct only with a single replica.
/// </summary>
public sealed class ClientIpRateLimiter : IDisposable
{
    private readonly PartitionedRateLimiter<HttpContext> _limiter;

    public ClientIpRateLimiter(IOptions<IpRateLimitOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        PermitsPerMinute = options.Value.PermitsPerMinute;
        var bucket = TokenBuckets.PerMinute(PermitsPerMinute);
        _limiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
            RateLimitPartition.GetTokenBucketLimiter(ClientIpPartition.KeyFor(context.Connection.RemoteIpAddress), _ => bucket));
    }

    public int PermitsPerMinute { get; }

    public RateLimitLease Acquire(HttpContext context) => _limiter.AttemptAcquire(context);

    public void Dispose() => _limiter.Dispose();
}
