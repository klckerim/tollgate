using System.Text.Json;
using Weir.Gateway.Budget;

namespace Weir.Gateway.Usage;

/// <summary>
/// Tokens billed for one completion. <see cref="Output"/> covers every billed output token, thinking included
/// (SPEC §5.4 step 3).
/// </summary>
public readonly record struct BilledTokens(long Input, long Output)
{
    /// <summary>What settles against the budget; saturates instead of overflowing.</summary>
    public long Total => Saturating.Add(Input, Output);
}

/// <summary>Reads a provider's <c>usage</c> by SPEC §5.4's rule.</summary>
public static class ProviderUsage
{
    // Duplicate keys are refused: `{"usage":…,"usage":…}` must not let a provider pick the smaller one.
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false };

    /// <summary>
    /// actual = max(<c>total_tokens</c>, <c>prompt_tokens</c> + <c>completion_tokens</c>) when <c>total_tokens</c> is
    /// present, otherwise the sum; input = <c>prompt_tokens</c>, output = actual − input. Null when the body isn't a JSON
    /// object, <c>usage</c> isn't an object, or a field is missing or not a non-negative integer: the caller settles
    /// at the estimate then.
    /// </summary>
    public static BilledTokens? Read(ReadOnlyMemory<byte> responseBody)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(responseBody, Strict);
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("usage", out var usage)
                || usage.ValueKind != JsonValueKind.Object
                || !TryReadCount(usage, "prompt_tokens", out var prompt)
                || !TryReadCount(usage, "completion_tokens", out var completion))
            {
                return null;
            }

            var actual = Saturating.Add(prompt, completion);
            if (usage.TryGetProperty("total_tokens", out _))
            {
                if (!TryReadCount(usage, "total_tokens", out var total))
                {
                    return null;
                }

                actual = Math.Max(actual, total);
            }

            return new BilledTokens(prompt, actual - prompt);
        }
    }

    private static bool TryReadCount(JsonElement usage, string name, out long count)
    {
        count = 0;
        return usage.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt64(out count)
            && count >= 0;
    }
}
