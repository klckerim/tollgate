using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;

namespace Weir.Gateway.RateLimiting;

/// <summary>
/// The global limit on chat completions in flight (SPEC §5.3). No queue: a request over the limit is refused at once,
/// because waiting would hold its connection and memory anyway. In memory, per instance.
/// </summary>
public sealed class ChatCompletionConcurrencyLimiter(IOptions<ConcurrencyLimitOptions> options) : IDisposable
{
    private readonly ConcurrencyLimiter _limiter = new(new ConcurrencyLimiterOptions
    {
        PermitLimit = options.Value.MaxRequests,
        QueueLimit = 0,
    });

    /// <summary>A lease that holds one slot until disposed; check <see cref="RateLimitLease.IsAcquired"/>.</summary>
    public RateLimitLease Acquire() => _limiter.AttemptAcquire();

    public void Dispose() => _limiter.Dispose();
}

/// <summary>Endpoint metadata: the endpoint counts against <see cref="ChatCompletionConcurrencyLimiter"/>.</summary>
public sealed class ConcurrencyLimitedMetadata
{
    public static readonly ConcurrencyLimitedMetadata Instance = new();

    private ConcurrencyLimitedMetadata()
    {
    }
}
