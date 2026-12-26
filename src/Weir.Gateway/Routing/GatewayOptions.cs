using Weir.Gateway.Providers;

namespace Weir.Gateway.Routing;

/// <summary>The <c>Weir</c> configuration section (SPEC §5.5).</summary>
public sealed class GatewayOptions
{
    public const string SectionName = "Weir";

    public Dictionary<string, ProviderOptions> Providers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Alias → targets in fallback order.</summary>
    public Dictionary<string, List<AliasTarget>> Aliases { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Price per (provider, model). A list, not a dictionary keyed by model id: model ids contain <c>/</c> and may
    /// contain <c>:</c>, the configuration key separator (SPEC §5.5). A target without a price gets no cost.
    /// </summary>
    public List<ModelPrice> Pricing { get; set; } = [];

    /// <summary>Larger request bodies get a 413 (SPEC §5.1). At most Kestrel's own limit (30,000,000 bytes).</summary>
    public long MaxRequestBodyBytes { get; set; } = 4 * 1024 * 1024;

    /// <summary>
    /// A request body with more JSON values (objects, arrays, strings, numbers, literals) gets a 400, before it is
    /// parsed into a tree: the tree's size depends on the number of values, not on the bytes (SPEC §5.1, §12).
    /// </summary>
    public long MaxRequestJsonValues { get; set; } = 100_000;

    /// <summary>
    /// A request body nested deeper gets a 400 (SPEC §5.1). At most 64, the depth System.Text.Json serializes by
    /// default: the body is serialized again for every upstream attempt.
    /// </summary>
    public int MaxRequestJsonDepth { get; set; } = 64;

    /// <summary>
    /// Larger (decompressed) provider responses fail the attempt, so a misbehaving provider can't exhaust memory.
    /// 4 MiB: far above any real non-streaming completion, small enough that the concurrency limit × this stays within
    /// a small instance's memory (SPEC §5.1, §12).
    /// </summary>
    public long MaxResponseBodyBytes { get; set; } = 4 * 1024 * 1024;

    /// <summary>Completion limits for requests that have none of their own (SPEC §5.1, ADR-0008).</summary>
    public CompletionCapOptions CompletionCaps { get; set; } = new();

    /// <summary>The margin on the locally counted prompt (SPEC §5.4, ADR-0008).</summary>
    public PromptEstimateOptions PromptEstimate { get; set; } = new();

    /// <summary>
    /// Characters per request the estimator tokenizes exactly; text beyond them is bounded by its UTF-8 byte count, so
    /// a huge prompt can't cost seconds of CPU (SPEC §5.4).
    /// </summary>
    public int EstimatorExactCountMaxChars { get; set; } = 262_144;

    /// <summary>Per-attempt timeout and overall deadline (SPEC §5.5).</summary>
    public TimeoutOptions Timeouts { get; set; } = new();

    /// <summary>One circuit breaker per provider (SPEC §5.5).</summary>
    public CircuitBreakerOptions CircuitBreaker { get; set; } = new();
}

/// <summary>
/// The <c>max_completion_tokens</c> Weir sends, and reserves, for a request without a completion limit. Fixed per alias:
/// it never shrinks to fit the remaining budget, and never touches a limit the client sent (ADR-0008).
/// </summary>
public sealed class CompletionCapOptions
{
    /// <summary>For every alias without a cap of its own. Thinking tokens count against it.</summary>
    public long Default { get; set; } = 4096;

    /// <summary>Alias → cap.</summary>
    public Dictionary<string, long> Aliases { get; set; } = new(StringComparer.Ordinal);

    public long For(string alias) => Aliases.TryGetValue(alias, out var cap) ? cap : Default;
}

/// <summary>
/// What a reservation adds to the prompt tokens Weir counts itself, because providers count more (measured on Groq and
/// Gemini, ADR-0008). Raise it when <c>weir.budget.overruns</c> shows prompts above their reservation.
/// </summary>
public sealed class PromptEstimateOptions
{
    /// <summary>Tokens reserved per <c>o200k_base</c> token of text; never more than the text's UTF-8 bytes.</summary>
    public double TextFactor { get; set; } = 1.5;

    /// <summary>The chat template around a request; Groq's is 67 tokens.</summary>
    public long TokensPerRequest { get; set; } = 100;

    /// <summary>The template around each message, and around each earlier tool call in it.</summary>
    public long TokensPerMessage { get; set; } = 8;

    /// <summary>The least any request reserves for its prompt: one empty message.</summary>
    public long Minimum => TokensPerRequest + TokensPerMessage;
}

/// <summary>
/// The provider breaker: it opens when, within <see cref="SamplingSeconds"/>, at least <see cref="MinimumThroughput"/>
/// attempts were made and at least <see cref="FailureRatio"/> of them were failures by SPEC §5.5's table; it stays
/// open for <see cref="BreakSeconds"/>, then lets one attempt through to probe.
/// </summary>
public sealed class CircuitBreakerOptions
{
    public double FailureRatio { get; set; } = 0.5;

    public double SamplingSeconds { get; set; } = 30;

    public int MinimumThroughput { get; set; } = 5;

    public double BreakSeconds { get; set; } = 30;
}

/// <summary>
/// Seconds as fractional numbers, so tests can use small values. Attempt and overall are measured with the app's
/// <see cref="TimeProvider"/>; connect is <see cref="System.Net.Http.SocketsHttpHandler.ConnectTimeout"/>, which keeps
/// its own clock.
/// </summary>
public sealed class TimeoutOptions
{
    /// <summary>One upstream call, from sending the request to the last byte of the response.</summary>
    public double AttemptSeconds { get; set; } = 30;

    /// <summary>All attempts of one request together; when it expires the request ends with a 502.</summary>
    public double OverallSeconds { get; set; } = 60;

    /// <summary>
    /// Setting up a connection (DNS, TCP, TLS), inside the attempt. The request body isn't sent before the connection
    /// exists, so a connect that times out is released and falls back (ADR-0003) without using up the whole attempt.
    /// </summary>
    public double ConnectSeconds { get; set; } = 5;

    /// <summary>
    /// Receiving a chat completion's request body, from the first read to the last byte. A slower body gets a 408 and
    /// frees its concurrency slot (SPEC §5.3). Measured with the app's <see cref="TimeProvider"/>.
    /// </summary>
    public double BodyReadSeconds { get; set; } = 15;

    /// <summary>
    /// Kestrel's <c>MinRequestBodyDataRate</c> for every request: a body that arrives slower than this, after Kestrel's
    /// 5 s grace period, is cut with a 408 before <see cref="BodyReadSeconds"/> runs out (SPEC §5.3).
    /// </summary>
    public double MinRequestBodyBytesPerSecond { get; set; } = 16 * 1024;

    public TimeSpan Attempt => TimeSpan.FromSeconds(AttemptSeconds);

    public TimeSpan BodyRead => TimeSpan.FromSeconds(BodyReadSeconds);

    public TimeSpan Connect => TimeSpan.FromSeconds(ConnectSeconds);

    public TimeSpan Overall => TimeSpan.FromSeconds(OverallSeconds);
}

/// <summary>USD per million tokens. Output covers every billed output token, thinking tokens included.</summary>
public sealed class ModelPrice
{
    public string Provider { get; set; } = string.Empty;

    public string Model { get; set; } = string.Empty;

    public decimal InputPer1M { get; set; }

    public decimal OutputPer1M { get; set; }
}

public sealed class AliasTarget
{
    public string Provider { get; set; } = string.Empty;

    public string Model { get; set; } = string.Empty;
}
