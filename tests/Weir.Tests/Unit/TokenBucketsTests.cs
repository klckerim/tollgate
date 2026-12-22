using System.Threading.RateLimiting;
using Weir.Gateway.RateLimiting;

namespace Weir.Tests.Unit;

/// <summary>The bucket shape of both limiters (SPEC §5.3).</summary>
public sealed class TokenBucketsTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(60)]
    [InlineData(600)]
    [InlineData(1_000)]
    [InlineData(60_001)]
    [InlineData(1_000_000)]
    [InlineData(int.MaxValue)]
    public void Average_refill_is_the_limit_per_minute_with_a_period_of_at_least_100_ms(int limit)
    {
        var options = TokenBuckets.PerMinute(limit);

        Assert.Equal(limit, options.TokenLimit);
        Assert.InRange(options.TokensPerPeriod, 1, limit);
        Assert.True(options.ReplenishmentPeriod >= TimeSpan.FromMilliseconds(99.9), options.ReplenishmentPeriod.ToString());
        var perMinute = options.TokensPerPeriod * (TimeSpan.FromMinutes(1) / options.ReplenishmentPeriod);
        Assert.Equal(limit, perMinute, tolerance: limit * 1e-6);
        Assert.Equal(options.ReplenishmentPeriod, TokenBuckets.Period(limit));
    }

    [Fact]
    public async Task A_bucket_with_a_high_limit_refills_after_it_was_emptied()
    {
        // 600,000 a minute was a 0.1 ms period, which a timer can't repeat: the bucket refilled once, then never.
        using var limiter = new TokenBucketRateLimiter(TokenBuckets.PerMinute(600_000));
        using (var all = limiter.AttemptAcquire(600_000))
        {
            Assert.True(all.IsAcquired);
        }

        using (var empty = limiter.AttemptAcquire())
        {
            Assert.False(empty.IsAcquired);
        }

        await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);

        using var refilled = limiter.AttemptAcquire();
        Assert.True(refilled.IsAcquired);
    }
}
