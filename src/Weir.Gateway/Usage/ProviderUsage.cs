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

    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

    /// <summary>
    /// Reads <c>usage</c>: actual = max(<c>total_tokens</c>, <c>prompt_tokens</c> + <c>completion_tokens</c>) when
    /// <c>total_tokens</c> is present, otherwise the sum; input = <c>prompt_tokens</c>, output = actual − input.
    /// </summary>
    /// <param name="usage">
    /// Null when <c>usage</c> isn't an object, a field is missing or not a non-negative integer, or a key appears twice:
    /// the caller settles at the estimate then.
    /// </param>
    /// <returns>
    /// False when the body isn't a JSON object at all: a 2xx like that is <c>upstream_invalid_response</c> (SPEC §5.1).
    /// A leading UTF-8 BOM is allowed; an object nested deeper than <see cref="JsonDocumentOptions.MaxDepth"/>'s default
    /// (64) counts as invalid, which no real completion is.
    /// </returns>
    public static bool TryRead(ReadOnlyMemory<byte> responseBody, out BilledTokens? usage)
    {
        usage = null;
        if (responseBody.Span.StartsWith(Utf8Bom))
        {
            responseBody = responseBody[Utf8Bom.Length..];
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(responseBody, Strict);
        }
        catch (JsonException)
        {
            // Rare: tell a body with a duplicate key (still an answer, usage unknown) from one that isn't JSON at all.
            return IsJsonObject(responseBody);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            usage = Read(root);
            return true;
        }
    }

    private static BilledTokens? Read(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usage)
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

    private static bool IsJsonObject(ReadOnlyMemory<byte> responseBody)
    {
        try
        {
            using var document = JsonDocument.Parse(responseBody);
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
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
