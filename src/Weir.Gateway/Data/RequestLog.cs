namespace Weir.Gateway.Data;

/// <summary>
/// One chat-completion request from an authenticated tenant (SPEC §5.6). Never holds prompt or completion content.
/// </summary>
public sealed class RequestLog
{
    public long Id { get; set; }

    public Guid TenantId { get; set; }

    /// <summary>Null when the request was rejected before its model alias was read.</summary>
    public string? Alias { get; set; }

    /// <summary>The provider that produced the final response; null when no upstream call was made.</summary>
    public string? Provider { get; set; }

    /// <summary>The upstream model id; null when no upstream call was made.</summary>
    public string? Model { get; set; }

    public int StatusCode { get; set; }

    public string? ErrorCode { get; set; }

    // bigint: an estimate can exceed int (max_tokens is any positive 64-bit integer, SPEC §5.1), and the 400 for an
    // estimate over the daily limit is logged with it.
    public long? PromptTokens { get; set; }

    /// <summary>Billed output tokens, thinking included: actual − prompt (SPEC §5.4).</summary>
    public long? CompletionTokens { get; set; }

    /// <summary>The reservation estimate; null when the request was rejected before estimating.</summary>
    public long? EstimatedTokens { get; set; }

    public bool UsageEstimated { get; set; }

    public decimal? CostUsd { get; set; }

    public int LatencyMs { get; set; }

    public int Attempts { get; set; }

    public bool FallbackUsed { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The request's W3C trace id, also sent as <c>x-weir-request-id</c> (SPEC §5.1, §5.6).</summary>
    public string? TraceId { get; set; }

    /// <summary>
    /// Why the answer ended, one of <see cref="Usage.FinishReasons"/>' values: <c>length</c> means it was cut at the
    /// completion limit (SPEC §5.6). Null without a usable answer, or when the provider said something else.
    /// </summary>
    public string? FinishReason { get; set; }
}
