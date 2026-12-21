using Microsoft.Extensions.Options;
using Tollgate.Gateway.Auth;
using Tollgate.Gateway.Providers;
using Tollgate.Gateway.Routing;

namespace Tollgate.Gateway.Endpoints;

public static partial class ChatCompletionsEndpoint
{
    /// <summary><c>POST /v1/chat/completions</c> (SPEC §5.1).</summary>
    public static RouteGroupBuilder MapChatCompletions(this RouteGroupBuilder v1)
    {
        v1.MapPost("/chat/completions", HandleAsync);
        return v1;
    }

    private static async Task<IResult> HandleAsync(
        HttpContext context,
        AliasCatalog aliases,
        ProviderForwarder forwarder,
        IOptions<GatewayOptions> options,
        ILoggerFactory loggerFactory)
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

        if (!aliases.TryGetTargets(request.Model, out var targets))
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

        // One target for now; fallback across targets comes with the attempt loop (SPEC §5.5).
        var target = targets[0];
        var logger = loggerFactory.CreateLogger("Tollgate.ChatCompletions");
        UpstreamResponse upstream;
        try
        {
            upstream = await forwarder.SendAsync(target, request.Body, context.RequestAborted);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The client went away; nobody is left to answer.
            return Results.Empty;
        }
        catch (Exception exception) when (IsUpstreamFailure(exception, context.RequestAborted))
        {
            LogUpstreamFailed(logger, exception, target.Provider);
            return UpstreamUnavailable();
        }

        if (IsPassedThrough(upstream.StatusCode))
        {
            return new UpstreamResult(upstream, target, attempts: 1);
        }

        // Upstream error bodies are never logged: they can echo request content.
        LogUpstreamStatus(logger, target.Provider, upstream.StatusCode);
        return UpstreamUnavailable();
    }

    /// <summary>
    /// 2xx, and 4xx that blame the request (SPEC §5.5: "any other 4xx"). 401/403/404/408/429 are the provider's or our
    /// configuration's problem, as are 3xx and 5xx.
    /// </summary>
    private static bool IsPassedThrough(int status) =>
        status is >= 200 and < 300
        || (status is >= 400 and < 500 && status is not (401 or 403 or 404 or 408 or 429));

    /// <summary>
    /// Connection errors, oversized or corrupt (e.g. bad gzip) responses, and cancellations that didn't come from the
    /// client: the provider failed, not Tollgate.
    /// </summary>
    private static bool IsUpstreamFailure(Exception exception, CancellationToken requestAborted) =>
        exception is HttpRequestException or IOException or InvalidDataException
        || (exception is OperationCanceledException && !requestAborted.IsCancellationRequested);

    private static IResult UpstreamUnavailable() =>
        OpenAiErrors.Result(
            StatusCodes.Status502BadGateway, "api_error", "upstream_unavailable",
            "The upstream provider could not complete the request.");

    [LoggerMessage(Level = LogLevel.Warning, Message = "Upstream call to {Provider} failed")]
    private static partial void LogUpstreamFailed(ILogger logger, Exception exception, string provider);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Upstream {Provider} answered {StatusCode}")]
    private static partial void LogUpstreamStatus(ILogger logger, string provider, int statusCode);
}
