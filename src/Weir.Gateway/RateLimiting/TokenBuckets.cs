using System.Threading.RateLimiting;

namespace Weir.Gateway.RateLimiting;

/// <summary>
/// The bucket shape both limiters use (SPEC §5.3): up to <c>limit</c> requests at once, refilled so the average is
/// exactly <c>limit</c> per minute and <c>Retry-After</c> stays short. Normally one token every <c>60 s / limit</c>;
/// above 600 a minute, several tokens per period, so the period stays at least 100 ms. A sub-millisecond period would
/// round to a zero-length timer, which fires once and never refills the bucket.
/// </summary>
public static class TokenBuckets
{
    private const int MaxPeriodsPerMinute = 600;

    public static TokenBucketRateLimiterOptions PerMinute(int permitsPerMinute)
    {
        var tokensPerPeriod = TokensPerPeriod(permitsPerMinute);
        return new TokenBucketRateLimiterOptions
        {
            TokenLimit = permitsPerMinute,
            TokensPerPeriod = tokensPerPeriod,
            ReplenishmentPeriod = Period(permitsPerMinute),
            QueueLimit = 0,
            AutoReplenishment = true,
        };
    }

    /// <summary>The time between two refills.</summary>
    public static TimeSpan Period(int permitsPerMinute) =>
        TimeSpan.FromTicks(TimeSpan.TicksPerMinute * TokensPerPeriod(permitsPerMinute) / permitsPerMinute);

    private static int TokensPerPeriod(int permitsPerMinute)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(permitsPerMinute);
        return (int)Math.Ceiling(permitsPerMinute / (double)MaxPeriodsPerMinute);
    }
}
