namespace Tollgate.Gateway.Data;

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

    public int? PromptTokens { get; set; }

    public int? CompletionTokens { get; set; }

    /// <summary>The reservation estimate; null when the request was rejected before estimating.</summary>
    public int? EstimatedTokens { get; set; }

    public bool UsageEstimated { get; set; }

    public decimal? CostUsd { get; set; }

    public int LatencyMs { get; set; }

    public int Attempts { get; set; }

    public bool FallbackUsed { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}
