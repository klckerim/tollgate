using System.Text.Json;
using System.Text.Json.Nodes;
using Weir.Gateway.Budget;

namespace Weir.Gateway.Endpoints;

/// <summary>
/// A parsed chat-completion request. The body is kept as a <see cref="JsonObject"/> so unknown fields reach the
/// provider untouched (SPEC §5.1).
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

    /// <summary>Parses and validates the body; on failure <paramref name="error"/> is the response to send.</summary>
    public static bool TryParse(ReadOnlyMemory<byte> utf8Json, out ChatRequest request, out IResult error)
    {
        request = null!;
        JsonNode? root;
        try
        {
            // Duplicate keys are rejected: `{"model":"a","model":"b"}` must not mean different things to different parsers.
            root = JsonNode.Parse(utf8Json.Span, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false });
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
            error = OpenAiErrors.Result(
                StatusCodes.Status400BadRequest, "invalid_request_error", "stream_not_supported",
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

    private static IResult InvalidRequest(string message) =>
        OpenAiErrors.Result(StatusCodes.Status400BadRequest, "invalid_request_error", "invalid_request", message);
}
