using System.Globalization;
using Microsoft.Extensions.Options;
using Weir.Gateway.Auth;
using Weir.Gateway.Budget;
using Weir.Gateway.Data;
using Weir.Gateway.Providers;
using Weir.Gateway.Routing;
using Weir.Gateway.Usage;

namespace Weir.Gateway.Endpoints;

/// <summary>
/// One chat completion: validate, estimate, reserve, forward, then settle or release with the usage-log row
/// (SPEC §5.1, §5.4, §5.6). Every request from an authenticated tenant whose body was read gets exactly one log row.
/// </summary>
public sealed partial class ChatCompletionHandler(
    AliasCatalog aliases,
    ProviderForwarder forwarder,
    TokenEstimator estimator,
    BudgetStore budget,
    RequestLogWriter logWriter,
    PriceList prices,
    WeirMetrics metrics,
    TimeProvider timeProvider,
    IOptions<GatewayOptions> options,
    ILogger<ChatCompletionHandler> logger)
{
    /// <summary>
    /// The log's status code when the client left before Weir answered (nginx's convention). Only ever logged: there
    /// is nobody left to send it to (SPEC §5.6).
    /// </summary>
    public const int ClientClosedRequest = 499;

    /// <summary>The log's error code that goes with <see cref="ClientClosedRequest"/>.</summary>
    public const string ClientDisconnected = "client_disconnected";

    /// <summary>
    /// The log's error code for a provider 4xx passed through to the client. Weir's constant, never the provider's code
    /// (SPEC §5.6).
    /// </summary>
    public const string UpstreamClientError = "upstream_client_error";

    private static readonly ApiError UpstreamUnavailable = new(
        StatusCodes.Status502BadGateway, "api_error", "upstream_unavailable",
        "The upstream provider could not complete the request.");

    private static readonly ApiError UpstreamInvalidResponse = new(
        StatusCodes.Status502BadGateway, "api_error", "upstream_invalid_response",
        "The upstream provider returned an invalid response.");

    private static readonly ApiError BudgetStoreUnavailable = new(
        StatusCodes.Status503ServiceUnavailable, "api_error", "service_unavailable",
        "The service is temporarily unavailable. Try again later.");

    private static readonly ApiError InternalError = new(
        StatusCodes.Status500InternalServerError, "api_error", "internal_error", "An internal error occurred.");

    public async Task<IResult> HandleAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var tenant = context.GetTenant();
        var call = new Call(tenant.Id, timeProvider.GetTimestamp());
        var aborted = context.RequestAborted;

        var limit = options.Value.MaxRequestBodyBytes;
        var body = await RequestBody.ReadAsync(context.Request, limit, aborted);
        if (body is null)
        {
            return await RejectAsync(call, new ApiError(
                StatusCodes.Status413PayloadTooLarge, "invalid_request_error", "payload_too_large",
                $"The request body is larger than {limit} bytes."));
        }

        if (!ChatRequest.TryParse(body.Value, out var request, out var invalid))
        {
            return await RejectAsync(call, invalid);
        }

        if (!aliases.TryGetTargets(request.Model, out var targets))
        {
            // The client's string stays out of the log: only configured aliases are recorded.
            return await RejectAsync(call, new ApiError(
                StatusCodes.Status404NotFound, "not_found_error", "model_not_found",
                $"The model '{request.Model}' does not exist."));
        }

        call.Alias = request.Model;
        if (!tenant.AllowedAliases.Contains(request.Model))
        {
            return await RejectAsync(call, new ApiError(
                StatusCodes.Status403Forbidden, "permission_error", "model_not_allowed",
                $"This API key is not allowed to use the model '{request.Model}'."));
        }

        var estimate = estimator.Estimate(request.Body);
        call.Estimate = estimate.Total;
        if (estimate.Total > tenant.DailyTokenLimit)
        {
            // It can never fit, so a 429 with Retry-After would mislead (SPEC §5.4 step 1). The reserve checks again.
            return await RejectAsync(call, ApiError.InvalidRequest(
                $"The request needs an estimated {estimate.Total} tokens, more than the daily limit of {tenant.DailyTokenLimit}."));
        }

        Reservation? reservation;
        try
        {
            reservation = await budget.TryReserveAsync(tenant.Id, estimate.Total, aborted);
        }
        catch (OperationCanceledException) when (aborted.IsCancellationRequested)
        {
            // Usually the client left before the statement was sent, so nothing was reserved. If the statement's own
            // timeout fired instead, it may have committed and nobody can release it: the case ADR-0002 accepts.
            await logWriter.WriteAsync(Log(call, ClientClosedRequest, ClientDisconnected));
            return Results.Empty;
        }
        catch (Exception exception) when (DatabaseFailures.IsDatabaseFailure(exception) || exception is OperationCanceledException)
        {
            // Fails closed: nothing goes upstream unmetered (SPEC §5.1).
            LogReserveFailed(logger, exception);
            return await RejectAsync(call, BudgetStoreUnavailable);
        }

        if (reservation is null)
        {
            context.Response.Headers.RetryAfter = SecondsUntilUtcMidnight();
            return await RejectAsync(call, new ApiError(
                StatusCodes.Status429TooManyRequests, "rate_limit_error", "budget_exceeded",
                "This request would exceed the daily token budget. The budget resets at 00:00 UTC."));
        }

        return await ForwardAsync(call, request, targets[0], estimate, reservation, aborted);
    }

    /// <summary>
    /// From here on the reservation is held, so every way out settles or releases it, with the log row.
    /// </summary>
    private async Task<IResult> ForwardAsync(
        Call call, ChatRequest request, RouteTarget target, TokenEstimate estimate, Reservation reservation,
        CancellationToken aborted)
    {
        try
        {
            // The client may have left while the reserve ran; then it must not cost an upstream call (ADR-0002).
            if (await budget.ReleaseIfAbortedAsync(reservation, Log(call, ClientClosedRequest, ClientDisconnected), aborted))
            {
                return Results.Empty;
            }
        }
        catch (Exception exception)
        {
            ReleaseFailed(exception, reservation);
            return Results.Empty;
        }

        // One target for now; fallback across targets comes with the attempt loop (SPEC §5.5).
        call.Target = target;
        call.Attempts = 1;
        var finished = false;
        try
        {
            UpstreamResponse upstream;
            try
            {
                upstream = await forwarder.SendAsync(target, request.Body, aborted);
            }
            catch (Exception) when (aborted.IsCancellationRequested)
            {
                // Whatever HttpClient made of the disconnect (cancellation, IOException…), the provider didn't fail.
                finished = true;
                await ReleaseAsync(reservation, Log(call, ClientClosedRequest, ClientDisconnected));
                return Results.Empty;
            }
            catch (Exception exception) when (IsUpstreamFailure(exception, aborted))
            {
                LogUpstreamFailed(logger, exception, target.Provider);
                finished = true;
                return await ReleaseWithErrorAsync(call, reservation, UpstreamUnavailable);
            }

            if (upstream.StatusCode is >= 200 and < 300)
            {
                var estimated = new BilledTokens(estimate.PromptTokens, estimate.CompletionTokens);
                if (!ProviderUsage.TryRead(upstream.Body, out var reported))
                {
                    // The provider did the work, so the estimate is settled; no fallback, it would bill again (SPEC §5.1).
                    // The body is neither returned nor logged.
                    LogUpstreamInvalidResponse(logger, target.Provider, upstream.StatusCode);
                    var invalid = Log(
                        call, UpstreamInvalidResponse.StatusCode, UpstreamInvalidResponse.Code, estimated,
                        usageEstimated: true, prices.CostUsd(target, estimated));
                    finished = true;
                    await SettleAsync(reservation, estimated.Total, invalid);
                    return UpstreamInvalidResponse.ToResult();
                }

                var billed = reported ?? estimated;
                var log = Log(
                    call, upstream.StatusCode, errorCode: null, billed, usageEstimated: reported is null,
                    prices.CostUsd(target, billed));
                finished = true;
                var remaining = await SettleAsync(reservation, billed.Total, log);
                return new UpstreamResult(upstream, target, call.Attempts, remaining);
            }

            if (IsClientError(upstream.StatusCode))
            {
                finished = true;
                await ReleaseAsync(reservation, Log(call, upstream.StatusCode, UpstreamClientError));
                return new UpstreamResult(upstream, target, call.Attempts, budgetRemaining: null);
            }

            // Upstream error bodies are never logged: they can echo request content.
            LogUpstreamStatus(logger, target.Provider, upstream.StatusCode);
            finished = true;
            return await ReleaseWithErrorAsync(call, reservation, UpstreamUnavailable);
        }
        catch (Exception) when (!finished)
        {
            // A bug in Weir: give the tokens back, then let the error handler answer 500 (SPEC §5.1).
            await ReleaseAsync(reservation, Log(call, InternalError.StatusCode, InternalError.Code));
            throw;
        }
    }

    private async Task<IResult> RejectAsync(Call call, ApiError error)
    {
        await logWriter.WriteAsync(Log(call, error.StatusCode, error.Code));
        return error.ToResult();
    }

    private async Task<IResult> ReleaseWithErrorAsync(Call call, Reservation reservation, ApiError error)
    {
        await ReleaseAsync(reservation, Log(call, error.StatusCode, error.Code));
        return error.ToResult();
    }

    /// <summary>
    /// Settles and returns the remaining budget, or null if the statement failed. The provider did the work, so the
    /// client gets its answer either way; the failure is logged and counted, and the reservation stays (SPEC §5.4).
    /// </summary>
    private async Task<long?> SettleAsync(Reservation reservation, long actualTokens, RequestLog log)
    {
        try
        {
            return await budget.SettleAsync(reservation, actualTokens, log);
        }
        catch (Exception exception)
        {
            metrics.SettleFailed();
            LogBudgetWriteFailed(logger, exception, "settle", reservation.TenantId);
            return null;
        }
    }

    /// <summary>Releases; a failure is logged and counted like a failed settle, and the answer stays the same.</summary>
    private async Task ReleaseAsync(Reservation reservation, RequestLog log)
    {
        try
        {
            await budget.ReleaseAsync(reservation, log);
        }
        catch (Exception exception)
        {
            ReleaseFailed(exception, reservation);
        }
    }

    private void ReleaseFailed(Exception exception, Reservation reservation)
    {
        metrics.SettleFailed();
        LogBudgetWriteFailed(logger, exception, "release", reservation.TenantId);
    }

    private RequestLog Log(
        Call call,
        int statusCode,
        string? errorCode,
        BilledTokens? billed = null,
        bool usageEstimated = false,
        decimal? costUsd = null) => new()
        {
            TenantId = call.TenantId,
            Alias = call.Alias,
            Provider = call.Target?.Provider,
            Model = call.Target?.Model,
            StatusCode = statusCode,
            ErrorCode = errorCode,
            PromptTokens = billed?.Input,
            CompletionTokens = billed?.Output,
            EstimatedTokens = call.Estimate,
            UsageEstimated = usageEstimated,
            CostUsd = costUsd,
            LatencyMs = (int)Math.Min(int.MaxValue, timeProvider.GetElapsedTime(call.StartedAt).TotalMilliseconds),
            Attempts = call.Attempts,
            FallbackUsed = false,
        };

    /// <summary>Whole seconds until the next UTC midnight, when the daily budget resets; at least 1.</summary>
    private string SecondsUntilUtcMidnight()
    {
        var now = timeProvider.GetUtcNow();
        var midnight = new DateTimeOffset(now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero);
        var seconds = Math.Max(1, (long)Math.Ceiling((midnight - now).TotalSeconds));
        return seconds.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 4xx that blame the request (SPEC §5.5: "any other 4xx"): passed through, nothing billed. 401/403/404/408/429 are
    /// the provider's or our configuration's problem, as are 3xx and 5xx.
    /// </summary>
    private static bool IsClientError(int status) =>
        status is >= 400 and < 500 && status is not (401 or 403 or 404 or 408 or 429);

    /// <summary>
    /// Connection errors, oversized or corrupt (e.g. bad gzip) responses, and cancellations that didn't come from the
    /// client: the provider failed, not Weir.
    /// </summary>
    private static bool IsUpstreamFailure(Exception exception, CancellationToken requestAborted) =>
        exception is HttpRequestException or IOException or InvalidDataException
        || (exception is OperationCanceledException && !requestAborted.IsCancellationRequested);

    /// <summary>What the log row needs to know about the request so far.</summary>
    private sealed class Call(Guid tenantId, long startedAt)
    {
        public Guid TenantId { get; } = tenantId;

        public long StartedAt { get; } = startedAt;

        /// <summary>Set once the model is known to be a configured alias; a client's string is never logged.</summary>
        public string? Alias { get; set; }

        public long? Estimate { get; set; }

        /// <summary>The target that was called; null while no upstream call was made.</summary>
        public RouteTarget? Target { get; set; }

        public int Attempts { get; set; }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Upstream call to {Provider} failed")]
    private static partial void LogUpstreamFailed(ILogger logger, Exception exception, string provider);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Upstream {Provider} answered {StatusCode}")]
    private static partial void LogUpstreamStatus(ILogger logger, string provider, int statusCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Upstream {Provider} answered {StatusCode} with a body that isn't a JSON object")]
    private static partial void LogUpstreamInvalidResponse(ILogger logger, string provider, int statusCode);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not reserve budget; answering 503")]
    private static partial void LogReserveFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Could not {Operation} a reservation of tenant {TenantId}; it stays in place and its log row is missing")]
    private static partial void LogBudgetWriteFailed(ILogger logger, Exception exception, string operation, Guid tenantId);
}
