using System.Text.Json;
using System.Text.Json.Nodes;
using Weir.Gateway.Budget;

namespace Weir.Gateway.Endpoints;

/// <summary>
/// A parsed chat-completion request. The body is kept as a <see cref="JsonObject"/>, so the fields Weir doesn't
/// interpret reach the provider as the client sent them (SPEC §5.1). Which fields may is <see cref="MeteredFields"/>'s
/// decision.
/// </summary>
public sealed class ChatRequest
{
    private ChatRequest(JsonObject body, string model)
    {
        Body = body;
        Model = model;
    }

    public JsonObject Body { get; }

    /// <summary>The alias the client asked for.</summary>
    public string Model { get; }

    /// <summary>
    /// Parses and validates the body; on failure <paramref name="error"/> is the error to answer with. The body is
    /// scanned once before the tree is built: more than <see cref="JsonShapeLimits.MaxValues"/> JSON values or nesting
    /// deeper than <see cref="JsonShapeLimits.MaxDepth"/> is refused, because the tree's size depends on the number of
    /// values, not on the bytes (SPEC §5.1, §12).
    /// </summary>
    public static bool TryParse(ReadOnlyMemory<byte> utf8Json, JsonShapeLimits limits, out ChatRequest request, out ApiError error)
    {
        request = null!;
        JsonNode? root;
        try
        {
            // First: the duplicate-key check below would throw something other than JsonException on such a key, and
            // the tree must not be built for a body over the limits.
            switch (Scan(utf8Json.Span, limits))
            {
                case ScanResult.TooManyValues:
                    error = InvalidRequest($"The request body has more than {limits.MaxValues} JSON values.");
                    return false;
                case ScanResult.TooDeep:
                    error = InvalidRequest($"The request body is nested deeper than {limits.MaxDepth} levels.");
                    return false;
                case ScanResult.UnpairedSurrogate:
                    error = InvalidRequest("The request body contains a string with an unpaired surrogate escape.");
                    return false;
            }

            // Duplicate keys are rejected: `{"model":"a","model":"b"}` must not mean different things to different parsers.
            root = JsonNode.Parse(
                utf8Json.Span,
                documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = limits.MaxDepth });
        }
        catch (JsonException)
        {
            error = InvalidRequest("The request body is not valid JSON.");
            return false;
        }

        if (root is not JsonObject body)
        {
            error = InvalidRequest("The request body must be a JSON object.");
            return false;
        }

        if (body["model"] is not JsonValue modelValue
            || !modelValue.TryGetValue(out string? model)
            || string.IsNullOrWhiteSpace(model))
        {
            error = InvalidRequest("'model' is required and must be a string.");
            return false;
        }

        if (body["messages"] is not JsonArray { Count: > 0 })
        {
            error = InvalidRequest("'messages' is required and must be a non-empty array.");
            return false;
        }

        bool streaming = false;
        if (body["stream"] is { } stream && !(stream is JsonValue value && value.TryGetValue(out streaming)))
        {
            error = InvalidRequest("'stream' must be a boolean.");
            return false;
        }

        if (streaming)
        {
            error = new ApiError(
                StatusCodes.Status400BadRequest, "invalid_request_error", ErrorCode.StreamNotSupported,
                "Streaming is not supported yet. Send the request with \"stream\": false.");
            return false;
        }

        if (!CompletionLimits.TryRead(body, out _, out var limitError))
        {
            error = InvalidRequest(limitError!);
            return false;
        }

        request = new ChatRequest(body, model);
        error = null!;
        return true;
    }

    private enum ScanResult
    {
        Ok,
        TooManyValues,
        TooDeep,
        UnpairedSurrogate,
    }

    /// <summary>
    /// One pass with <see cref="Utf8JsonReader"/>, allocating nothing but the strings it must decode. Counts every JSON
    /// value (object, array, string, number, literal; property names are not values) and stops at the first limit
    /// exceeded. Also finds a string or property name with an escape such as <c>\ud800</c> without its other half:
    /// valid JSON grammar but no valid string, so it could be neither estimated nor forwarded. Raw invalid UTF-8 is
    /// refused by the reader itself, so only escaped strings need decoding.
    /// </summary>
    /// <exception cref="JsonException">The body isn't valid JSON.</exception>
    private static ScanResult Scan(ReadOnlySpan<byte> utf8Json, JsonShapeLimits limits)
    {
        // One level more than allowed, so that the reader doesn't throw before the depth is checked below.
        var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions { MaxDepth = limits.MaxDepth + 1 });
        long values = 0;
        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject or JsonTokenType.StartArray:
                    // CurrentDepth is 0 for the root container, so it nests CurrentDepth + 1 containers.
                    if (reader.CurrentDepth + 1 > limits.MaxDepth)
                    {
                        return ScanResult.TooDeep;
                    }

                    break;
                case JsonTokenType.PropertyName:
                    if (reader.ValueIsEscaped && !TryDecode(ref reader))
                    {
                        return ScanResult.UnpairedSurrogate;
                    }

                    continue;
                case JsonTokenType.String:
                    if (reader.ValueIsEscaped && !TryDecode(ref reader))
                    {
                        return ScanResult.UnpairedSurrogate;
                    }

                    break;
                case JsonTokenType.Number or JsonTokenType.True or JsonTokenType.False or JsonTokenType.Null:
                    break;
                default:
                    // EndObject, EndArray, comments (not allowed by default): not values.
                    continue;
            }

            if (++values > limits.MaxValues)
            {
                return ScanResult.TooManyValues;
            }
        }

        return ScanResult.Ok;
    }

    private static bool TryDecode(ref Utf8JsonReader reader)
    {
        try
        {
            _ = reader.GetString();
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static ApiError InvalidRequest(string message) => ApiError.InvalidRequest(message);
}

/// <summary>
/// Bounds on a request body's JSON shape, checked before the body is parsed into a tree (SPEC §5.1). The tree costs
/// about 100–200 bytes per value whatever the value holds, so the value count, not the byte count, bounds its size.
/// </summary>
public readonly record struct JsonShapeLimits(long MaxValues, int MaxDepth);
