using System.Text.Json.Nodes;

namespace Weir.Gateway.Budget;

/// <summary>
/// The request fields that bound how many completion tokens a provider may bill: <c>max_completion_tokens</c>,
/// <c>max_tokens</c> and <c>n</c> (SPEC §5.1).
/// </summary>
/// <remarks>
/// They are validated, not just read: the body goes upstream unchanged, so a value Weir ignored (say <c>1e5</c> or
/// <c>"100000"</c>) could still be honoured by a lenient provider and produce tokens nobody reserved.
/// </remarks>
/// <param name="MaxTokens"><c>max_completion_tokens</c> ?? <c>max_tokens</c>; <see langword="null"/> when neither is set.</param>
/// <param name="Choices"><c>n</c>, the number of completions; 1 when not set.</param>
public readonly record struct CompletionLimits(long? MaxTokens, long Choices)
{
    /// <summary>
    /// Reads the limits. Each field may be absent or <see langword="null"/>; otherwise it must be a positive integer
    /// (a JSON number without fraction or exponent that fits a 64-bit integer).
    /// </summary>
    public static bool TryRead(JsonObject body, out CompletionLimits limits, out string? error)
    {
        ArgumentNullException.ThrowIfNull(body);
        limits = default;

        // Both are checked even when max_completion_tokens wins: the provider sees both.
        if (!TryReadPositive(body, "max_completion_tokens", out var maxCompletionTokens, out error)
            || !TryReadPositive(body, "max_tokens", out var maxTokens, out error)
            || !TryReadPositive(body, "n", out var choices, out error))
        {
            return false;
        }

        limits = new CompletionLimits(maxCompletionTokens ?? maxTokens, choices ?? 1);
        return true;
    }

    private static bool TryReadPositive(JsonObject body, string name, out long? value, out string? error)
    {
        value = null;
        error = null;

        var node = body[name];
        if (node is null)
        {
            return true;
        }

        if (node is JsonValue json && json.TryGetValue(out long number) && number > 0)
        {
            value = number;
            return true;
        }

        error = $"'{name}' must be a positive integer.";
        return false;
    }
}
