using System.Text.Json.Nodes;

namespace Weir.Gateway.Budget;

/// <summary>
/// The request fields that bound how many completion tokens a provider may bill: <c>max_completion_tokens</c>,
/// <c>max_tokens</c> and <c>n</c> (SPEC §5.1).
/// </summary>
/// <remarks>
/// They are validated, not just read: the client's limits go upstream unchanged, so a value Weir ignored (say <c>1e5</c> or
/// <c>"100000"</c>) could still be honoured by a lenient provider and produce tokens nobody reserved.
/// </remarks>
/// <param name="MaxTokens"><c>max_completion_tokens</c> ?? <c>max_tokens</c>; <see langword="null"/> when neither is set.</param>
/// <param name="Choices"><c>n</c>, the number of completions; 1 when not set.</param>
/// <param name="Field">
/// The field that holds <paramref name="MaxTokens"/>, for messages: a client that uses <c>max_tokens</c> must not be told to
/// add the other one, because Gemini refuses a request with both.
/// </param>
public readonly record struct CompletionLimits(long? MaxTokens, long Choices, string Field = CompletionLimits.NewField)
{
    private const string NewField = "max_completion_tokens";
    private const string OldField = "max_tokens";

    /// <summary>
    /// Reads the limits. Each field may be absent or <see langword="null"/>; otherwise it must be a positive integer
    /// (a JSON number without fraction or exponent that fits a 64-bit integer).
    /// </summary>
    public static bool TryRead(JsonObject body, out CompletionLimits limits, out string? error)
    {
        ArgumentNullException.ThrowIfNull(body);
        limits = default;

        // Both are checked even when max_completion_tokens wins: the provider sees both.
        if (!TryReadPositive(body, NewField, out var maxCompletionTokens, out error)
            || !TryReadPositive(body, OldField, out var maxTokens, out error)
            || !TryReadPositive(body, "n", out var choices, out error))
        {
            return false;
        }

        limits = new CompletionLimits(
            maxCompletionTokens ?? maxTokens,
            choices ?? 1,
            maxCompletionTokens is null && maxTokens is not null ? OldField : NewField);
        return true;
    }

    /// <summary>
    /// Makes sure the body holds a completion limit: a request without one gets <c>max_completion_tokens</c> =
    /// <paramref name="cap"/> (SPEC §5.1, ADR-0008). A limit the client sent stays as it is, also above the cap. The
    /// reservation is read from the same body afterwards, so what is reserved is what the provider is told.
    /// </summary>
    /// <returns>True when the cap was set.</returns>
    /// <exception cref="ArgumentException">A limit is invalid; validate with <see cref="TryRead"/> first.</exception>
    public static bool ApplyCap(JsonObject body, long cap)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cap);
        if (!TryRead(body, out var limits, out var error))
        {
            throw new ArgumentException(error, nameof(body));
        }

        if (limits.MaxTokens is not null)
        {
            return false;
        }

        // A null one: Gemini refuses a request that has both fields.
        body.Remove(OldField);
        body[NewField] = cap;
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
