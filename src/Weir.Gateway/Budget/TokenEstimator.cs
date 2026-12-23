using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.ML.Tokenizers;

namespace Weir.Gateway.Budget;

/// <summary>The tokens a request reserves before it goes upstream (SPEC §5.4 step 1).</summary>
public readonly record struct TokenEstimate(long PromptTokens, long CompletionTokens)
{
    /// <summary>Prompt + completion, saturating at <see cref="long.MaxValue"/> instead of overflowing.</summary>
    public long Total => Saturating.Add(PromptTokens, CompletionTokens);
}

/// <summary>
/// Estimates a chat completion's token use: prompt tokens counted locally with <c>o200k_base</c> over the text content
/// of all messages (plus the names and arguments of earlier tool calls), plus the UTF-8 byte length of the JSON of
/// <c>tools</c>, the legacy <c>functions</c>, the legacy <c>function_call</c> of earlier assistant messages,
/// <c>response_format</c> and every content part that isn't text, plus the completion budget
/// (<c>max_completion_tokens</c> ?? <c>max_tokens</c> ?? <c>DefaultCompletionReserve</c>) × <c>n</c> (SPEC §5.1, §5.4).
/// </summary>
/// <remarks>
/// An estimate, not a count: other providers' tokenizers differ, and per-message formatting tokens are not counted.
/// For JSON text the byte length is an upper bound on its tokens (see below); for an image it is no token count at all:
/// a base64 data URI is over-estimated, an image given by URL under-estimated (SPEC §12). Settlement with the
/// provider's reported usage corrects the total.
/// <para>
/// Tokenizing costs CPU in proportion to the text (about 0.25–0.4 µs per character for adversarial input). Only the
/// first <c>maxExactChars</c> characters of a request are counted exactly; a text that doesn't fit in what is left of
/// that allowance is bounded by its UTF-8 byte count instead. That is an upper bound, because <c>o200k_base</c> is a
/// byte-level BPE whose every token covers at least one byte, so only very large prompts are over-reserved.
/// </para>
/// </remarks>
public sealed class TokenEstimator
{
    // Loading the vocabulary is expensive; one instance serves every estimator and request.
    private static readonly Lazy<Tokenizer> O200kBase = new(() => TiktokenTokenizer.CreateForEncoding("o200k_base"));

    // Compact, and non-ASCII text as raw UTF-8 rather than \uXXXX escapes, so the length is close to what a client sends.
    // Characters it still escapes (quotes, control characters, emoji) only make the bound looser.
    private static readonly JsonWriterOptions CompactUnescaped = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly long _defaultCompletionReserve;
    private readonly int _maxExactChars;

    public TokenEstimator(long defaultCompletionReserve, int maxExactChars)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(defaultCompletionReserve);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxExactChars);
        _defaultCompletionReserve = defaultCompletionReserve;
        _maxExactChars = maxExactChars;
    }

    /// <summary>
    /// Loads the vocabulary now instead of on the first request; <see cref="TokenizerWarmup"/> calls it at startup.
    /// </summary>
    public static void Warm() => _ = O200kBase.Value;

    /// <exception cref="ArgumentException">
    /// <c>max_completion_tokens</c>, <c>max_tokens</c> or <c>n</c> is invalid; validate with
    /// <see cref="CompletionLimits.TryRead"/> first.
    /// </exception>
    public TokenEstimate Estimate(JsonObject body)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (!CompletionLimits.TryRead(body, out var limits, out var error))
        {
            throw new ArgumentException(error, nameof(body));
        }

        var completion = Saturating.Multiply(limits.MaxTokens ?? _defaultCompletionReserve, limits.Choices);
        // One writer per request, reset for every node it measures. Stream.Null: only the count is needed; its buffer
        // grows to the largest single value, bounded by MaxRequestBodyBytes.
        using var writer = new Utf8JsonWriter(Stream.Null, CompactUnescaped);
        var counter = new PromptCounter(_maxExactChars, writer);
        var prompt = counter.Count(body["messages"])
            + counter.JsonByteCount(body["tools"])
            + counter.JsonByteCount(body["functions"])
            + counter.JsonByteCount(body["response_format"]);
        return new TokenEstimate(prompt, completion);
    }

    /// <summary>Counts one request's prompt, spending the exact-count allowance as it goes.</summary>
    /// <remarks>
    /// Text is tokenized; everything else, including a malformed value where text belongs, is counted by its JSON size:
    /// never zero for content a lenient provider might accept and bill.
    /// </remarks>
    private struct PromptCounter(int maxExactChars, Utf8JsonWriter writer)
    {
        private long _exactCharsLeft = maxExactChars;

        public long Count(JsonNode? messages)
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

                if (message["content"] is JsonArray parts)
                {
                    foreach (var part in parts)
                    {
                        // Anything that isn't a text part (an image, audio, a file, or a malformed part) counts by size.
                        tokens += part is JsonObject textPart && StringOf(textPart["type"]) == "text"
                            ? CountText(textPart["text"])
                            : JsonByteCount(part);
                    }
                }
                else
                {
                    tokens += CountText(message["content"]);
                }

                // Earlier tool calls are sent back to the model as text; in agent loops they are often most of the history.
                if (message["tool_calls"] is JsonArray toolCalls)
                {
                    foreach (var call in toolCalls)
                    {
                        if (call is JsonObject toolCall && toolCall["function"] is JsonObject function)
                        {
                            tokens += CountText(function["name"]) + CountText(function["arguments"]);
                        }
                    }
                }

                // The deprecated single function call of an earlier assistant message: counted by size, like `functions`.
                tokens += JsonByteCount(message["function_call"]);
            }

            return tokens;
        }

        /// <summary>The <c>o200k_base</c> tokens of a string; anything else but null counts its JSON size.</summary>
        private long CountText(JsonNode? node) =>
            node is JsonValue value && value.TryGetValue(out string? text) ? Count(text) : JsonByteCount(node);

        /// <summary>The UTF-8 byte length of a node's compact JSON; 0 for an absent or null node.</summary>
        public readonly long JsonByteCount(JsonNode? node)
        {
            if (node is null)
            {
                return 0;
            }

            writer.Reset(Stream.Null);
            node.WriteTo(writer);
            writer.Flush();
            return writer.BytesCommitted;
        }

        private long Count(string? text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return 0;
            }

            if (text.Length > _exactCharsLeft)
            {
                return Encoding.UTF8.GetByteCount(text);
            }

            _exactCharsLeft -= text.Length;
            return CountExactly(text);
        }
    }

    private static string? StringOf(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    private static int CountExactly(string text)
    {
        // The tokenizer reads "<|endoftext|>" as one special token, but a provider bills text a client sends as text
        // (about 7 tokens). Breaking "<|" makes the tokenizer read it as text too, at worst one token more.
        if (text.Contains("<|", StringComparison.Ordinal))
        {
            text = text.Replace("<|", "< |", StringComparison.Ordinal);
        }

        return O200kBase.Value.CountTokens(text);
    }
}

internal static class Saturating
{
    public static long Add(long a, long b) => b > long.MaxValue - a ? long.MaxValue : a + b;

    public static long Multiply(long a, long b) => a > long.MaxValue / b ? long.MaxValue : a * b;
}
