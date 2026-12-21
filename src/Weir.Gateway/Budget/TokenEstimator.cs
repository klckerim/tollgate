using System.Text.Json.Nodes;
using Microsoft.ML.Tokenizers;

namespace Weir.Gateway.Budget;

/// <summary>The tokens a request reserves before it goes upstream (SPEC §5.4 step 1).</summary>
public readonly record struct TokenEstimate(long PromptTokens, long CompletionTokens)
{
    /// <summary>Prompt + completion, saturating at <see cref="long.MaxValue"/> instead of overflowing.</summary>
    public long Total => CompletionTokens > long.MaxValue - PromptTokens ? long.MaxValue : PromptTokens + CompletionTokens;
}

/// <summary>
/// Estimates a chat completion's token use: prompt tokens counted locally with <c>o200k_base</c> over the text content
/// of all messages (plus the names and arguments of earlier tool calls), plus the completion budget
/// <c>max_completion_tokens</c> ?? <c>max_tokens</c> ?? <c>DefaultCompletionReserve</c> (SPEC §5.1, §5.4).
/// </summary>
/// <remarks>
/// An estimate, not a count: other providers' tokenizers differ, and image parts, tool definitions and per-message
/// formatting tokens are not counted. Settlement with the provider's reported usage corrects the total. Limits that
/// aren't a positive integer fall back to the next source.
/// </remarks>
public sealed class TokenEstimator
{
    // Loading the vocabulary is expensive; one instance serves every estimator and request.
    private static readonly Lazy<Tokenizer> O200kBase = new(() => TiktokenTokenizer.CreateForEncoding("o200k_base"));

    private readonly long _defaultCompletionReserve;

    public TokenEstimator(long defaultCompletionReserve)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(defaultCompletionReserve);
        _defaultCompletionReserve = defaultCompletionReserve;
    }

    public TokenEstimate Estimate(JsonObject body)
    {
        ArgumentNullException.ThrowIfNull(body);
        return new TokenEstimate(CountPromptTokens(body["messages"]), CompletionBudget(body));
    }

    private long CompletionBudget(JsonObject body) =>
        TryGetPositiveInteger(body["max_completion_tokens"], out var completion) ? completion
        : TryGetPositiveInteger(body["max_tokens"], out var legacy) ? legacy
        : _defaultCompletionReserve;

    private static bool TryGetPositiveInteger(JsonNode? node, out long value)
    {
        value = 0;
        return node is JsonValue json && json.TryGetValue(out value) && value > 0;
    }

    private static long CountPromptTokens(JsonNode? messages)
    {
        if (messages is not JsonArray list)
        {
            return 0;
        }

        long tokens = 0;
        foreach (var node in list)
        {
            // The indexer throws on anything but an object; a malformed message is the provider's to reject.
            if (node is not JsonObject message)
            {
                continue;
            }

            switch (message["content"])
            {
                case JsonValue content when content.TryGetValue(out string? text):
                    tokens += Count(text);
                    break;

                case JsonArray parts:
                    foreach (var part in parts)
                    {
                        if (part is JsonObject textPart && StringOf(textPart["type"]) == "text")
                        {
                            tokens += Count(StringOf(textPart["text"]));
                        }
                    }

                    break;
            }

            // Earlier tool calls are sent back to the model as text; in agent loops they are often most of the history.
            if (message["tool_calls"] is JsonArray toolCalls)
            {
                foreach (var call in toolCalls)
                {
                    if (call is JsonObject toolCall && toolCall["function"] is JsonObject function)
                    {
                        tokens += Count(StringOf(function["name"])) + Count(StringOf(function["arguments"]));
                    }
                }
            }
        }

        return tokens;
    }

    private static string? StringOf(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    private static int Count(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        // The tokenizer reads "<|endoftext|>" as one special token, but a provider bills text a client sends as text
        // (about 7 tokens). Breaking "<|" makes the tokenizer read it as text too, at worst one token more.
        if (text.Contains("<|", StringComparison.Ordinal))
        {
            text = text.Replace("<|", "< |", StringComparison.Ordinal);
        }

        return O200kBase.Value.CountTokens(text);
    }
}
