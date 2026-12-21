using System.Threading.RateLimiting;

namespace Weir.Gateway.RateLimiting;

/// <summary>
/// The bucket shape both limiters use (SPEC §5.3): up to <c>limit</c> requests at once, then one more every
/// <c>60 s / limit</c>, so the average is exactly <c>limit</c> per minute and <c>Retry-After</c> stays short.
/// </summary>
public static class TokenBuckets
{
    public static TokenBucketRateLimiterOptions PerMinute(int permitsPerMinute)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(permitsPerMinute);
        return new TokenBucketRateLimiterOptions
        {
            TokenLimit = permitsPerMinute,
            TokensPerPeriod = 1,
            ReplenishmentPeriod = Period(permitsPerMinute),
            QueueLimit = 0,
            AutoReplenishment = true,
        };
    }

    /// <summary>The time one token takes to come back.</summary>
    public static TimeSpan Period(int permitsPerMinute) => TimeSpan.FromTicks(TimeSpan.TicksPerMinute / permitsPerMinute);
}
