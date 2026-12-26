using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.ML.Tokenizers;
using Weir.Gateway.Routing;

namespace Weir.Gateway.Budget;

/// <summary>The tokens a request reserves before it goes upstream (SPEC §5.4 step 1).</summary>
public readonly record struct TokenEstimate(long PromptTokens, long CompletionTokens)
{
    /// <summary>Prompt + completion, saturating at <see cref="long.MaxValue"/> instead of overflowing.</summary>
    public long Total => Saturating.Add(PromptTokens, CompletionTokens);
}

/// <summary>
/// Estimates the most tokens a chat completion can cost: the prompt, counted locally with a margin for what the
/// providers count differently, plus the completion limit the provider is sent (<c>max_completion_tokens</c> ??
/// <c>max_tokens</c>) × <c>n</c> (SPEC §5.1, §5.4, ADR-0008).
/// </summary>
/// <remarks>
/// A text costs min(<c>TextFactor</c> × its <c>o200k_base</c> tokens + what other tokenizers split more finely, its
/// UTF-8 bytes); see <see cref="PromptCounter"/>. Every text field of every message counts, and so do the names,
/// arguments and ids of earlier tool calls. <c>tools</c>, <c>tool_choice</c>, their legacy forms <c>functions</c> and
/// <c>function_call</c>, <c>response_format</c> and anything that isn't text count the UTF-8 byte length of their JSON.
/// On top come <c>TokensPerRequest</c> and <c>TokensPerMessage</c> for the provider's chat template.
/// <para>
/// The margin is measured, not proven: a provider's tokenizer may still split a text more finely. Settlement with the
/// reported usage corrects the total. Requests whose cost isn't in the request at all (an image, a provider-run search)
/// never get here: <see cref="Endpoints.MeteredFields"/> refuses them.
/// </para>
/// <para>
/// Tokenizing costs CPU in proportion to the text (about 0.25–0.4 µs per character for adversarial input). Only the
/// first <c>maxExactChars</c> characters of a request are tokenized; a text that doesn't fit in what is left of that
/// allowance costs its UTF-8 byte count. That is an upper bound for any tokenizer whose every token covers at least one
/// byte, as <c>o200k_base</c>'s do, so only very large prompts are over-reserved.
/// </para>
/// </remarks>
public sealed class TokenEstimator
{
    /// <summary>In a run of one character, other tokenizers need a token for about this many characters.</summary>
    private const long RunCharsPerToken = 16;

    // Loading the vocabulary is expensive; one instance serves every estimator and request.
    private static readonly Lazy<Tokenizer> O200kBase = new(() => TiktokenTokenizer.CreateForEncoding("o200k_base"));

    // Compact, and non-ASCII text as raw UTF-8 rather than \uXXXX escapes, so the length is close to what a client sends.
    // Characters it still escapes (quotes, control characters, emoji) only make the bound looser.
    private static readonly JsonWriterOptions CompactUnescaped = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly int _maxExactChars;
    private readonly PromptEstimateOptions _margin;

    public TokenEstimator(int maxExactChars, PromptEstimateOptions margin)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxExactChars);
        ArgumentNullException.ThrowIfNull(margin);
        _maxExactChars = maxExactChars;
        _margin = margin;
    }

    /// <summary>
    /// Loads the vocabulary now instead of on the first request; <see cref="TokenizerWarmup"/> calls it at startup.
    /// </summary>
    public static void Warm() => _ = O200kBase.Value;

    /// <exception cref="ArgumentException">
    /// <c>max_completion_tokens</c>, <c>max_tokens</c> or <c>n</c> is invalid (validate with
    /// <see cref="CompletionLimits.TryRead"/> first), or there is no completion limit: then nothing bounds the answer,
    /// so there is nothing to reserve (<see cref="CompletionLimits.ApplyCap"/> sets one).
    /// </exception>
    public TokenEstimate Estimate(JsonObject body)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (!CompletionLimits.TryRead(body, out var limits, out var error))
        {
            throw new ArgumentException(error, nameof(body));
        }

        if (limits.MaxTokens is not { } maxTokens)
        {
            throw new ArgumentException("The request has no completion limit.", nameof(body));
        }

        var completion = Saturating.Multiply(maxTokens, limits.Choices);
        // One writer per request, reset for every node it measures. Stream.Null: only the count is needed; its buffer
        // grows to the largest single value, bounded by MaxRequestBodyBytes.
        using var writer = new Utf8JsonWriter(Stream.Null, CompactUnescaped);
        var counter = new PromptCounter(_maxExactChars, _margin, writer);
        var prompt = _margin.TokensPerRequest
            + counter.Count(body["messages"])
            + counter.JsonByteCount(body["tools"])
            + counter.JsonByteCount(body["tool_choice"])
            + counter.JsonByteCount(body["functions"])
            + counter.JsonByteCount(body["function_call"])
            + counter.JsonByteCount(body["response_format"]);
        return new TokenEstimate(prompt, completion);
    }

    /// <summary>Counts one request's prompt, spending the exact-count allowance as it goes.</summary>
    /// <remarks>
    /// Text is tokenized; everything else, including a malformed value where text belongs, is counted by its JSON size:
    /// never zero for content a lenient provider might accept and bill.
    /// </remarks>
    private struct PromptCounter(int maxExactChars, PromptEstimateOptions margin, Utf8JsonWriter writer)
    {
        private long _exactCharsLeft = maxExactChars;

        /// <summary>
        /// The most expensive name of a called tool, and how many tool results there are: Groq's template repeats the
        /// name in the header of every result.
        /// </summary>
        private long _toolName;
        private long _toolResults;

        public long Count(JsonNode? messages)
        {
            if (messages is not JsonArray list)
            {
                return 0;
            }

            long tokens = 0;
            foreach (var node in list)
            {
                // Anything but an object is refused before the estimate (MeteredFields).
                if (node is JsonObject message)
                {
                    tokens += margin.TokensPerMessage + CountMessage(message);
                }
            }

            return tokens + _toolResults * _toolName;
        }

        private long CountMessage(JsonObject message)
        {
            long tokens = 0;
            foreach (var (name, value) in message)
            {
                tokens += (name, value) switch
                {
                    ("role", JsonValue) => CountRole(value),
                    ("content", JsonArray parts) => CountParts(parts),
                    // Sent back to the model as text; in agent loops they are often most of the history.
                    ("tool_calls", JsonArray calls) => CountToolCalls(calls),
                    ("function_call", JsonObject call) => CountFunctionCall(call),
                    _ => CountText(value),
                };
            }

            if (StringOf(message["role"]) == "tool")
            {
                _toolResults++;
            }

            return tokens;
        }

        /// <summary>The roles providers know are part of the per-message overhead; anything else isn't free.</summary>
        private readonly long CountRole(JsonNode role) => StringOf(role) switch
        {
            "system" or "developer" or "user" or "assistant" or "tool" or "function" => 0,
            _ => JsonByteCount(role),
        };

        private long CountParts(JsonArray parts)
        {
            long tokens = 0;
            foreach (var part in parts)
            {
                // Only text and refusals pass MeteredFields; the size keeps anything else from being free.
                tokens += part is JsonObject textPart && StringOf(textPart["type"]) is "text" or "refusal"
                    ? CountText(textPart["text"]) + CountText(textPart["refusal"])
                    : JsonByteCount(part);
            }

            return tokens;
        }

        private long CountToolCalls(JsonArray calls)
        {
            long tokens = 0;
            foreach (var call in calls)
            {
                if (call is JsonObject toolCall && toolCall["function"] is JsonObject function)
                {
                    var name = CountText(function["name"]);
                    _toolName = Math.Max(_toolName, name);
                    // The template wraps every call like a message of its own.
                    tokens += margin.TokensPerMessage + name + CountText(function["arguments"])
                        + CountText(toolCall["id"]) + JsonByteCount(toolCall["extra_content"]);
                }
                else
                {
                    tokens += JsonByteCount(call);
                }
            }

            return tokens;
        }

        /// <summary>The deprecated single call of an assistant message, by size like the deprecated <c>functions</c>.</summary>
        private long CountFunctionCall(JsonObject call)
        {
            _toolName = Math.Max(_toolName, JsonByteCount(call["name"]));
            return JsonByteCount(call);
        }

        /// <summary>The cost of a string; anything else but null counts its JSON size.</summary>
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

            long bytes = Encoding.UTF8.GetByteCount(text);
            if (text.Length > _exactCharsLeft)
            {
                return bytes;
            }

            _exactCharsLeft -= text.Length;
            var (split, runs) = SplitMoreFinelyElsewhere(text);
            return Math.Min(bytes, (long)Math.Ceiling(margin.TextFactor * CountExactly(text)) + runs / RunCharsPerToken + split);
        }

        /// <summary>
        /// What <c>o200k_base</c> packs into long tokens and Gemini's tokenizer doesn't (measured, ADR-0008): every
        /// digit is a token of its own; so is every change from one kind of whitespace to another; a whitespace
        /// character other than space, tab and line feed (carriage return, no-break space, the ideographic space of
        /// Chinese and Japanese text) is one token per UTF-8 byte, and breaks the run it stands in; a run of one
        /// character needs a token for every 16 or so.
        /// </summary>
        private static (long Split, long Runs) SplitMoreFinelyElsewhere(string text)
        {
            long split = 0;
            long runs = 0;
            var previous = Rune.ReplacementChar;
            foreach (var rune in text.EnumerateRunes())
            {
                if (Rune.IsDigit(rune))
                {
                    split++;
                }
                else if (Rune.IsWhiteSpace(rune) && !IsPlainSpace(rune))
                {
                    split += rune.Utf8SequenceLength + 1;
                }
                else if (rune == previous)
                {
                    runs++;
                }
                else if (IsPlainSpace(rune) && IsPlainSpace(previous))
                {
                    split++;
                }

                previous = rune;
            }

            return (split, runs);

            static bool IsPlainSpace(Rune rune) => rune.Value is ' ' or '\t' or '\n';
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
