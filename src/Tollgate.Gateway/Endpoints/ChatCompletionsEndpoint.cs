using Microsoft.Extensions.Options;
using Tollgate.Gateway.Auth;
using Tollgate.Gateway.Routing;

namespace Tollgate.Gateway.Endpoints;

public static class ChatCompletionsEndpoint
{
    /// <summary><c>POST /v1/chat/completions</c> (SPEC §5.1).</summary>
    public static RouteGroupBuilder MapChatCompletions(this RouteGroupBuilder v1)
    {
        v1.MapPost("/chat/completions", HandleAsync);
        return v1;
    }

    private static async Task<IResult> HandleAsync(
        HttpContext context, AliasCatalog aliases, IOptions<GatewayOptions> options)
    {
        var tenant = context.GetTenant();
        var limit = options.Value.MaxRequestBodyBytes;

        var body = await RequestBody.ReadAsync(context.Request, limit, context.RequestAborted);
        if (body is null)
        {
            return OpenAiErrors.Result(
                StatusCodes.Status413PayloadTooLarge, "invalid_request_error", "payload_too_large",
                $"The request body is larger than {limit} bytes.");
        }

        if (!ChatRequest.TryParse(body.Value, out var request, out var invalid))
        {
            return invalid;
        }

        if (!aliases.TryGetTargets(request.Model, out _))
        {
            return OpenAiErrors.Result(
                StatusCodes.Status404NotFound, "not_found_error", "model_not_found",
                $"The model '{request.Model}' does not exist.");
        }

        if (!tenant.AllowedAliases.Contains(request.Model))
        {
            return OpenAiErrors.Result(
                StatusCodes.Status403Forbidden, "permission_error", "model_not_allowed",
                $"This API key is not allowed to use the model '{request.Model}'.");
        }

        // Forwarding comes in the next step.
        return OpenAiErrors.Result(
            StatusCodes.Status501NotImplemented, "api_error", "not_implemented", "Forwarding is not implemented yet.");
    }
}
