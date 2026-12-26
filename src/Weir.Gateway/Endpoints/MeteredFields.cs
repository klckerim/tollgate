using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Weir.Gateway.Endpoints;

/// <summary>
/// Weir forwards nothing whose token cost it can't estimate before sending it (ADR-0008, SPEC §5.1): a reservation
/// only means something if the request holds everything the provider will bill as prompt. An allow-list, so a field a
/// provider adds later is refused until somebody has looked at what it costs. A field that is known here is either
/// counted by <see cref="Budget.TokenEstimator"/> or has no effect on the token count.
/// </summary>
/// <remarks>
/// <see langword="null"/> and an empty array mean "not set" for any field: SDKs send them when they replay an
/// assistant message. An empty object doesn't: <c>"web_search_options": {}</c> switches search on.
/// </remarks>
public static class MeteredFields
{
    /// <summary>A client's own field name is echoed in the error, up to this length.</summary>
    private const int MaxNameLength = 64;

    private static readonly FrozenSet<string> Body = new[]
    {
        "model", "messages", "stream", "stream_options", "n", "max_completion_tokens", "max_tokens",
        // Sampling and output settings: they change which tokens come out, within the completion limit.
        "temperature", "top_p", "top_k", "min_p", "seed", "stop", "presence_penalty", "frequency_penalty", "logit_bias",
        "logprobs", "top_logprobs", "verbosity", "reasoning_effort", "reasoning_format", "include_reasoning",
        // Counted as prompt.
        "response_format", "tools", "tool_choice", "functions", "function_call",
        "parallel_tool_calls", "disable_tool_validation",
        // Labels and routing; never part of the prompt. service_tier changes the price, not the tokens.
        "user", "safety_identifier", "metadata", "store", "service_tier", "prompt_cache_key", "prompt_cache_retention",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Message fields that hold a string, counted as text.</summary>
    private static readonly FrozenSet<string> MessageText =
        new[] { "role", "name", "refusal", "reasoning", "reasoning_content", "tool_call_id" }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// False when the request holds something Weir can't meter; <paramref name="error"/> names the first such field.
    /// </summary>
    public static bool TryCheck(JsonObject body, out string? error)
    {
        ArgumentNullException.ThrowIfNull(body);
        error = CheckBody(body)?.Message;
        return error is null;
    }

    /// <summary>
    /// What is refused and where. The path is put together on the way out, so a request that passes costs no strings: a
    /// body can hold 100,000 values.
    /// </summary>
    private sealed record Refusal(string Path, string Hint)
    {
        public string Message => $"'{Path}' is not supported: Weir can't tell how many tokens it would cost. {Hint}";

        public Refusal In(string field) => this with { Path = Shorten(field) + Path };

        /// <summary>The same for a field inside an object that has a path of its own.</summary>
        public Refusal InNested(string field) => this with { Path = "." + Shorten(field) + Path };

        public Refusal At(int index) => this with { Path = $"[{index}]{Path}" };

        private static string Shorten(string name)
        {
            if (name.Length <= MaxNameLength)
            {
                return name;
            }

            // Not between the halves of a surrogate pair.
            var end = char.IsHighSurrogate(name[MaxNameLength - 1]) ? MaxNameLength - 1 : MaxNameLength;
            return name[..end] + "…";
        }
    }

    private static readonly Refusal NotText = new("", "Message content must be text.");
    private static readonly Refusal NotAFunction = new("", "Only tools of type 'function' are allowed.");
    private static readonly Refusal Unknown = new("", "Remove this field.");
    private static readonly Refusal Reference = new("", "Write out the definition instead of referring to it.");

    private static Refusal? CheckBody(JsonObject body)
    {
        foreach (var (name, value) in body)
        {
            if (IsNotSet(value))
            {
                continue;
            }

            var refusal = name switch
            {
                "messages" => CheckEach(value, NotText, CheckMessage),
                "tools" => CheckEach(value, NotAFunction, CheckTool),
                "tool_choice" => IsString(value) ? null : CheckTool(value),
                "functions" or "response_format" => CheckSchema(value),
                _ => Body.Contains(name) ? null : Unknown,
            };
            if (refusal is not null)
            {
                return refusal.In(name);
            }
        }

        return null;
    }

    private static Refusal? CheckMessage(JsonNode? message) => CheckFields(message, NotText, static (name, value) => name switch
    {
        "content" => IsString(value) ? null : CheckEach(value, NotText, CheckContentPart),
        "tool_calls" => CheckEach(value, NotAFunction, CheckToolCall),
        "function_call" => CheckCalledFunction(value),
        "extra_content" => CheckExtraContent(value),
        _ => !MessageText.Contains(name) ? Unknown : IsString(value) ? null : NotText,
    });

    /// <summary>
    /// Only text, also the text of an earlier refusal: any other part's cost isn't in the request (an image, audio, a file).
    /// </summary>
    private static Refusal? CheckContentPart(JsonNode? part) => TypeOf(part) is not ("text" or "refusal")
        ? NotText
        : CheckFields(part, NotText, static (name, value) =>
            name == "type" || (name is "text" or "refusal" && IsString(value)) ? null : NotText);

    /// <summary>A function the client runs. Tools the provider runs itself add their results to the prompt.</summary>
    private static Refusal? CheckTool(JsonNode? tool) => TypeOf(tool) != "function"
        ? NotAFunction
        : CheckFields(tool, NotAFunction, static (name, value) => name switch
        {
            "type" => null,
            "function" => CheckSchema(value),
            _ => NotAFunction,
        });

    /// <summary>
    /// A schema costs its size, as long as it holds no references. Gemini writes out what a <c>$ref</c> points to every
    /// time: 928 bytes of nested references were billed 4,605 tokens, and each level of nesting multiplies it. A
    /// property that is merely called <c>$ref</c> has an object as its value, not a string.
    /// </summary>
    private static Refusal? CheckSchema(JsonNode? node) => node switch
    {
        JsonObject => CheckFields(node, Reference, static (name, value) =>
            name == "$ref" && IsString(value) ? Reference : CheckSchema(value)),
        JsonArray => CheckEach(node, Reference, CheckSchema),
        _ => null,
    };

    /// <summary>An earlier call, replayed by the client. Some clients leave the type out.</summary>
    private static Refusal? CheckToolCall(JsonNode? call) => call is JsonObject fields && !IsNotSet(fields["type"]) && TypeOf(call) != "function"
        ? NotAFunction
        : CheckFields(call, NotAFunction, static (name, value) => name switch
        {
            "type" => null,
            "id" => IsString(value) ? null : NotText,
            "index" => value is JsonValue && value.GetValueKind() == JsonValueKind.Number ? null : Unknown,
            "function" => CheckCalledFunction(value),
            "extra_content" => CheckExtraContent(value),
            _ => Unknown,
        });

    /// <summary>The name and arguments of an earlier call; arguments that aren't a string are counted by their size.</summary>
    private static Refusal? CheckCalledFunction(JsonNode? function) => CheckFields(
        function, NotAFunction, static (name, value) => name == "arguments" || (name == "name" && IsString(value)) ? null : Unknown);

    /// <summary>
    /// Gemini's thought signature, which it requires back with every tool call. Counted by its size: one measured
    /// signature was 1,097 bytes and cost about 150 tokens.
    /// </summary>
    private static Refusal? CheckExtraContent(JsonNode? extra) =>
        extra is JsonObject { Count: 1 } fields && fields["google"] is JsonObject google
            && google.All(static field => field.Key is "thought_signature" or "thought" && field.Value is null or JsonValue)
            ? null
            : Unknown;

    private static Refusal? CheckEach(JsonNode? node, Refusal notAList, Func<JsonNode?, Refusal?> check)
    {
        if (node is not JsonArray list)
        {
            return notAList;
        }

        for (var i = 0; i < list.Count; i++)
        {
            if (check(list[i]) is { } refusal)
            {
                return refusal.At(i);
            }
        }

        return null;
    }

    /// <summary>Checks every field that is set; <paramref name="notAnObject"/> when there are no fields to check.</summary>
    private static Refusal? CheckFields(JsonNode? node, Refusal notAnObject, Func<string, JsonNode?, Refusal?> check)
    {
        if (node is not JsonObject fields)
        {
            return notAnObject;
        }

        foreach (var (name, value) in fields)
        {
            if (!IsNotSet(value) && check(name, value) is { } refusal)
            {
                return refusal.InNested(name);
            }
        }

        return null;
    }

    private static bool IsNotSet(JsonNode? value) => value is null or JsonArray { Count: 0 };

    private static bool IsString(JsonNode? value) => value is JsonValue && value.GetValueKind() == JsonValueKind.String;

    private static string? TypeOf(JsonNode? node) =>
        node is JsonObject item && item["type"] is JsonValue type && type.TryGetValue(out string? name) ? name : null;
}
