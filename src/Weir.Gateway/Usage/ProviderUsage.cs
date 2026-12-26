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

/// <summary>
/// The <c>finish_reason</c> values Weir logs and counts (SPEC §5.6): OpenAI's. Anything else a provider sends is its own
/// text and stays out of the log and the metrics.
/// </summary>
public static class FinishReasons
{
    public const string Length = "length";

    /// <summary>The metric's value for a missing or unknown reason.</summary>
    public const string Unknown = "unknown";

    private static readonly string[] Known = ["stop", Length, "tool_calls", "content_filter", "function_call"];

    /// <summary>
    /// The reason of a completion's choices; with several, <c>length</c> if any was cut, otherwise the first known one.
    /// </summary>
    public static string? Read(JsonElement completion)
    {
        if (!completion.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? first = null;
        foreach (var choice in choices.EnumerateArray())
        {
            if (choice.ValueKind == JsonValueKind.Object
                && choice.TryGetProperty("finish_reason", out var reason)
                && reason.ValueKind == JsonValueKind.String
                && FindKnown(reason) is { } known)
            {
                if (known == Length)
                {
                    return Length;
                }

                first ??= known;
            }
        }

        return first;
    }

    private static string? FindKnown(JsonElement reason)
    {
        try
        {
            return Array.Find(Known, reason.ValueEquals);
        }
        catch (InvalidOperationException)
        {
            return null; // an unpaired surrogate escape, e.g. "\ud800": not text, so not a known reason
        }
    }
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
    /// Null when <c>usage</c> isn't an object, a field is missing or not a non-negative integer, or the keys can't be trusted (one
    /// appears twice, or isn't text):
    /// the caller settles at the estimate then.
    /// </param>
    /// <param name="finishReason">Why the answer ended, if it is one of <see cref="FinishReasons"/>' values.</param>
    /// <returns>
    /// False when the body isn't a JSON object at all: a 2xx like that is <c>upstream_invalid_response</c> (SPEC §5.1).
    /// A leading UTF-8 BOM is allowed; an object nested deeper than <see cref="JsonDocumentOptions.MaxDepth"/>'s default
    /// (64) counts as invalid, which no real completion is.
    /// </returns>
    public static bool TryRead(ReadOnlyMemory<byte> responseBody, out BilledTokens? usage, out string? finishReason)
    {
        usage = null;
        finishReason = null;
        if (responseBody.Span.StartsWith(Utf8Bom))
        {
            responseBody = responseBody[Utf8Bom.Length..];
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(responseBody, Strict);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // Rare: tell a body with a duplicate key, or with a name that isn't text ("\ud800", which the duplicate check
            // throws on), from one that isn't JSON at all. The first two are still an answer, with unknown usage.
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
            finishReason = FinishReasons.Read(root);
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
