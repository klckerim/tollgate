namespace Weir.Gateway.Budget;

/// <summary>
/// Loads the <c>o200k_base</c> vocabulary in the background at startup, so the first chat completion doesn't pay for
/// it. In the background rather than before the server starts, like the migrations: startup and the liveness probe
/// don't wait for it. A request that arrives first waits on the same load (the tokenizer is a thread-safe lazy).
/// </summary>
public sealed class TokenizerWarmup : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.Run(TokenEstimator.Warm, stoppingToken);
}
