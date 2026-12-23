using Weir.Gateway.Usage;

namespace Weir.Gateway.Endpoints;

/// <summary>Errors in the OpenAI shape: <c>{"error": {"message", "type", "code"}}</c> (SPEC §5.1).</summary>
public static class OpenAiErrors
{
    public static IResult Result(int statusCode, string type, ErrorCode code, string message)
    {
        ArgumentNullException.ThrowIfNull(code);
        return Results.Json(new OpenAiErrorResponse(new OpenAiError(message, type, code.Value)), statusCode: statusCode);
    }

    /// <summary>Writes the error and makes <paramref name="code"/> the request's <c>weir.requests</c> outcome.</summary>
    public static Task WriteAsync(HttpContext context, int statusCode, string type, ErrorCode code, string message)
    {
        ArgumentNullException.ThrowIfNull(code);
        context.SetOutcome(code.Value);
        context.Response.StatusCode = statusCode;
        return context.Response.WriteAsJsonAsync(
            new OpenAiErrorResponse(new OpenAiError(message, type, code.Value)), context.RequestAborted);
    }
}

public sealed record OpenAiErrorResponse(OpenAiError Error);

public sealed record OpenAiError(string Message, string Type, string Code);
