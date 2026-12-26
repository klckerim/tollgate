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
/// One chat completion: validate, estimate, reserve, try the alias's targets in order, then settle or release with the
/// usage-log row (SPEC §5.1, §5.4, §5.5, §5.6). Every request from an authenticated tenant whose body was read gets exactly one log row.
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
    private static readonly ErrorCode ClientDisconnected = ErrorCode.ClientDisconnected;

    private static readonly ErrorCode UpstreamClientError = ErrorCode.UpstreamClientError;

    private static readonly ApiError UpstreamUnavailable = new(
        StatusCodes.Status502BadGateway, "api_error", ErrorCode.UpstreamUnavailable,
        "The upstream provider could not complete the request.");

    private static readonly ApiError UpstreamInvalidResponse = new(
        StatusCodes.Status502BadGateway, "api_error", ErrorCode.UpstreamInvalidResponse,
        "The upstream provider returned an invalid response.");

    private static readonly ApiError UpstreamCircuitOpen = new(
        StatusCodes.Status503ServiceUnavailable, "api_error", ErrorCode.UpstreamCircuitOpen,
        "Every provider for this model is temporarily unavailable. Try again later.");

    private static readonly ApiError BudgetStoreUnavailable = new(
        StatusCodes.Status503ServiceUnavailable, "api_error", ErrorCode.ServiceUnavailable,
        "The service is temporarily unavailable. Try again later.");

    private static readonly ApiError BodyReadTimeout = new(
        StatusCodes.Status408RequestTimeout, "invalid_request_error", ErrorCode.RequestTimeout,
        "The request body was not received in time.");

    private static readonly ApiError InternalError = new(
        StatusCodes.Status500InternalServerError, "api_error", ErrorCode.InternalError, "An internal error occurred.");

    public async Task<IResult> HandleAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var tenant = context.GetTenant();
        var call = new Call(
            tenant.Id, tenant.Name, timeProvider.GetTimestamp(), context.Features.Get<RequestOutcome>(), context.GetRequestId());
        var aborted = context.RequestAborted;

        var limit = options.Value.MaxRequestBodyBytes;
        ReadOnlyMemory<byte>? body;
        using (var deadline = new CancellationTokenSource(options.Value.Timeouts.BodyRead, timeProvider))
        using (var reading = CancellationTokenSource.CreateLinkedTokenSource(aborted, deadline.Token))
        {
            try
            {
                body = await RequestBody.ReadAsync(context.Request, limit, reading.Token);
            }
            catch (Exception exception) when (!aborted.IsCancellationRequested
                && ((deadline.IsCancellationRequested && exception is OperationCanceledException)
                    || exception is BadHttpRequestException { StatusCode: StatusCodes.Status408RequestTimeout }))
            {
                // Our deadline, or Kestrel's minimum data rate: either way the body came too slowly, and holding the
                // concurrency slot for it would let a slow client starve everyone (SPEC §5.3). The rest of the body is
                // not worth draining.
                context.Response.Headers.Connection = "close";
                return await RejectAsync(call, BodyReadTimeout);
            }
        }

        if (body is null)
        {
            return await RejectAsync(call, new ApiError(
                StatusCodes.Status413PayloadTooLarge, "invalid_request_error", ErrorCode.PayloadTooLarge,
                $"The request body is larger than {limit} bytes."));
        }

        if (!ChatRequest.TryParse(
                body.Value,
                new JsonShapeLimits(options.Value.MaxRequestJsonValues, options.Value.MaxRequestJsonDepth),
                out var request,
                out var invalid))
        {
            return await RejectAsync(call, invalid);
        }

        // Before anything is estimated: what Weir can't meter doesn't go upstream (ADR-0008).
        if (!MeteredFields.TryCheck(request.Body, out var unmetered))
        {
            return await RejectAsync(call, ApiError.InvalidRequest(unmetered!));
        }

        if (!aliases.TryGetTargets(request.Model, out var targets))
        {
            // The client's string stays out of the log: only configured aliases are recorded.
            return await RejectAsync(call, new ApiError(
                StatusCodes.Status404NotFound, "not_found_error", ErrorCode.ModelNotFound,
                $"The model '{request.Model}' does not exist."));
        }

        call.Alias = request.Model;
        if (!tenant.AllowedAliases.Contains(request.Model))
        {
            return await RejectAsync(call, new ApiError(
                StatusCodes.Status403Forbidden, "permission_error", ErrorCode.ModelNotAllowed,
                $"This API key is not allowed to use the model '{request.Model}'."));
        }

        // From here on the body has a completion limit, and the reservation is computed from that body: the provider can't
        // bill more output than was reserved (ADR-0008).
        call.CapApplied = CompletionLimits.ApplyCap(request.Body, aliases.CompletionCap(request.Model));
        CompletionLimits.TryRead(request.Body, out var limits, out _);
        call.Limits = limits;
        var estimate = estimator.Estimate(request.Body);
        call.Estimate = estimate.Total;
        if (estimate.Total > tenant.DailyTokenLimit)
        {
            // It can never fit, so a 429 with Retry-After would mislead (SPEC §5.4 step 1). The reserve checks again.
            return await RejectAsync(
                call, ApiError.InvalidRequest(BudgetMessages.OverDailyLimit(estimate, limits, tenant.DailyTokenLimit)));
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
            await WriteLogAsync(call, Log(call, ClientClosedRequest, ClientDisconnected));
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
            return await RejectOverBudgetAsync(context, call, estimate);
        }

        return await ForwardAsync(context, call, request, targets, estimate, reservation);
    }

    /// <summary>
    /// The attempt loop (SPEC §5.5). From here on a reservation is held, or was settled at the estimate for an attempt
    /// the provider may have billed, so every way out settles or releases with the request's one log row (SPEC §5.4,
    /// ADR-0003).
    /// </summary>
    private async Task<IResult> ForwardAsync(
        HttpContext context, Call call, ChatRequest request, IReadOnlyList<RouteTarget> targets, TokenEstimate estimate,
        Reservation reservation)
    {
        var aborted = context.RequestAborted;
        try
        {
            // The client may have left while the reserve ran; then it must not cost an upstream call (ADR-0002).
            if (await budget.ReleaseIfAbortedAsync(reservation, Log(call, ClientClosedRequest, ClientDisconnected), aborted))
            {
                call.Written(ClientDisconnected);
                return Results.Empty;
            }
        }
        catch (Exception exception)
        {
            call.Written(ClientDisconnected);
            ReleaseFailed(exception, reservation);
            return Results.Empty;
        }

        var estimated = new BilledTokens(estimate.PromptTokens, estimate.CompletionTokens);
        // The overall deadline covers all attempts (SPEC §5.5); an attempt sees it and the client leaving as one token.
        using var deadline = new CancellationTokenSource(options.Value.Timeouts.Overall, timeProvider);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(aborted, deadline.Token);
        // Null after an attempt was settled at the estimate: the next target needs a reservation of its own.
        Reservation? held = reservation;
        // The attempt in flight, until its outcome has been applied to the budget.
        UpstreamAttempt? attempt = null;
        // Why the previous target was left; counted in weir.fallbacks only once the next target is really tried, so a
        // request that ends between targets (client gone, deadline, budget refused) counts no fallback.
        (string Provider, string Reason)? leaving = null;
        var finished = false;
        try
        {
            for (var index = 0; index < targets.Count; index++)
            {
                var target = targets[index];
                if (index > 0 && stop.IsCancellationRequested)
                {
                    // The client left or the deadline expired between attempts; a carried-over reservation was never
                    // used, and the attempts already billed stay counted.
                    finished = true;
                    var gone = aborted.IsCancellationRequested;
                    var log = gone
                        ? Log(call, ClientClosedRequest, ClientDisconnected)
                        : Log(call, UpstreamUnavailable.StatusCode, UpstreamUnavailable.Code);
                    if (held is null)
                    {
                        await WriteLogAsync(call, log);
                    }
                    else
                    {
                        await ReleaseAsync(call, held, log);
                    }

                    return gone ? Results.Empty : UpstreamUnavailable.ToResult();
                }

                if (held is null)
                {
                    var (again, rejected) = await ReserveAgainAsync(context, call, estimate);
                    if (rejected is not null)
                    {
                        finished = true;
                        return rejected;
                    }

                    held = again!;
                }

                if (leaving is { } left)
                {
                    metrics.FallbackTaken(call.Alias!, left.Provider, left.Reason);
                    leaving = null;
                }

                attempt = forwarder.Prepare(target, request.Body);
                var previousTarget = call.Target;
                call.Target = target;
                call.Attempts++;
                var attemptStarted = timeProvider.GetTimestamp();
                var result = await forwarder.SendAsync(attempt, stop.Token);

                if (result.Outcome == AttemptOutcome.Skipped)
                {
                    // Circuit open: no call was made, so it isn't an attempt; the reservation carries over (SPEC §5.5).
                    call.Target = previousTarget;
                    call.Attempts--;
                    attempt = null;
                    LogCircuitOpen(logger, target.Provider);
                    leaving = (target.Provider, AttemptMetrics.FallbackReason(result));
                    continue;
                }

                var attemptDuration = timeProvider.GetElapsedTime(attemptStarted);

                if (result.Outcome == AttemptOutcome.Cancelled)
                {
                    // The client left or the deadline expired: the call is cancelled, but the provider may already
                    // have billed it (ADR-0003). No fallback either way.
                    finished = true;
                    metrics.UpstreamAttempted(target, attemptDuration, AttemptMetrics.ErrorType(result, decision: null));
                    var abandoned = AttemptDecision.ForAbandoned(result.RequestSent);
                    if (aborted.IsCancellationRequested)
                    {
                        await FinishAsync(call, held, abandoned, estimated, ClientClosedRequest, ClientDisconnected);
                        return Results.Empty;
                    }

                    LogDeadlineExpired(logger, target.Provider, result.RequestSent);
                    await FinishAsync(call, held, abandoned, estimated, UpstreamUnavailable.StatusCode, UpstreamUnavailable.Code);
                    return UpstreamUnavailable.ToResult();
                }

                var (decision, reported, finishReason) = Decide(target, result);
                metrics.UpstreamAttempted(target, attemptDuration, AttemptMetrics.ErrorType(result, decision));
                var upstream = result.Response;
                switch (decision.Action)
                {
                    case AttemptAction.Return when upstream!.StatusCode is >= 200 and < 300:
                        {
                            var billed = reported ?? estimated;
                            call.FallbackUsed = index > 0;
                            finished = true;
                            var remaining = await SettleAsync(call, held, billed.Total, Log(
                                call, upstream.StatusCode, errorCode: null, billed, usageEstimated: reported is null,
                                prices.CostUsd(target, billed), finishReason));
                            RecordBilled(call, target, billed);
                            metrics.AnswerFinished(call.Alias!, target, finishReason, call.CapApplied);
                            metrics.Settled(target, estimate, billed);
                            return new UpstreamResult(upstream, target, call.Attempts, remaining);
                        }

                    case AttemptAction.Return:
                        call.FallbackUsed = index > 0;
                        finished = true;
                        await ReleaseAsync(call, held, Log(call, upstream!.StatusCode, UpstreamClientError));
                        return new UpstreamResult(upstream, target, call.Attempts, budgetRemaining: null);

                    case AttemptAction.ReturnInvalidResponse:
                        // The provider did the work: the estimate is settled, and no fallback, it would bill again
                        // (SPEC §5.1). The body is neither returned nor logged.
                        call.FallbackUsed = index > 0;
                        finished = true;
                        await FinishAsync(
                            call, held, decision, estimated, UpstreamInvalidResponse.StatusCode, UpstreamInvalidResponse.Code);
                        return UpstreamInvalidResponse.ToResult();

                    case AttemptAction.Fallback when index < targets.Count - 1:
                        leaving = (target.Provider, AttemptMetrics.FallbackReason(result));
                        if (decision.Budget == AttemptBudget.SettleEstimate)
                        {
                            await SettleBilledAttemptAsync(call, held, target, estimated);
                            held = null;
                        }

                        // Otherwise the reservation carries over to the next target.
                        attempt = null;
                        continue;

                    default:
                        // The last target failed too.
                        finished = true;
                        await FinishAsync(
                            call, held, decision, estimated, UpstreamUnavailable.StatusCode, UpstreamUnavailable.Code);
                        return UpstreamUnavailable.ToResult();
                }
            }

            // Only reached when the last targets were skipped because their circuits are open (or, impossibly, an
            // alias without targets: the options validator refuses that).
            finished = true;
            if (call.Attempts == 0)
            {
                // Nothing was called: the original reservation is still held.
                context.Response.Headers.RetryAfter = BreakSeconds();
                await ReleaseAsync(call, held!, Log(call, UpstreamCircuitOpen.StatusCode, UpstreamCircuitOpen.Code));
                return UpstreamCircuitOpen.ToResult();
            }

            // A mix of failed and skipped targets.
            var failed = Log(call, UpstreamUnavailable.StatusCode, UpstreamUnavailable.Code);
            if (held is null)
            {
                await WriteLogAsync(call, failed);
            }
            else
            {
                await ReleaseAsync(call, held, failed);
            }

            return UpstreamUnavailable.ToResult();
        }
        catch (Exception) when (!finished)
        {
            // A bug in Weir; the error handler answers 500 (SPEC §5.1). If the attempt in flight had sent its body,
            // the provider may have billed it (ADR-0003).
            var decision = AttemptDecision.ForAbandoned(attempt?.RequestSent == true);
            if (held is null)
            {
                await WriteLogAsync(call, Log(call, InternalError.StatusCode, InternalError.Code));
            }
            else
            {
                await FinishAsync(call, held, decision, estimated, InternalError.StatusCode, InternalError.Code);
            }

            throw;
        }
    }

    /// <summary>Applies the decision table (SPEC §5.5) to an attempt that wasn't cancelled, and logs what it saw.</summary>
    private (AttemptDecision Decision, BilledTokens? Reported, string? FinishReason) Decide(RouteTarget target, AttemptResult result)
    {
        if (result.Response is not { } upstream)
        {
            LogUpstreamFailed(logger, result.Error, target.Provider, result.TimedOut, result.RequestSent);
            return (AttemptDecision.ForNoResponse(result.RequestSent), null, null);
        }

        BilledTokens? reported = null;
        string? finishReason = null;
        var body = upstream.Body switch
        {
            null => result.MissingBody!.Value,
            // A non-2xx body's shape doesn't change the decision; only whether there is one to pass on.
            _ when upstream.StatusCode is < 200 or >= 300 => ResponseBody.Other,
            var bytes => ProviderUsage.TryRead(bytes, out reported, out finishReason) ? ResponseBody.JsonObject : ResponseBody.Other,
        };
        var decision = AttemptDecision.ForResponse(upstream.StatusCode, body);

        // Upstream bodies are never logged: they can echo request content.
        if (upstream.Body is null)
        {
            LogUpstreamUnreadable(logger, result.Error, target.Provider, upstream.StatusCode);
        }
        else if (decision.Action == AttemptAction.ReturnInvalidResponse)
        {
            LogUpstreamInvalidResponse(logger, target.Provider, upstream.StatusCode);
        }
        else if (upstream.StatusCode is < 200 or >= 300)
        {
            LogUpstreamStatus(logger, target.Provider, upstream.StatusCode);
        }

        if (decision.ProviderConfigError)
        {
            LogProviderConfigError(logger, target.Provider, target.Model, upstream.StatusCode);
        }

        return (decision, reported, finishReason);
    }

    /// <summary>
    /// Ends the request with the last attempt's budget outcome and the request's log row. Only the estimate or a
    /// release here: settling reported usage goes through the success path.
    /// </summary>
    private async Task FinishAsync(
        Call call, Reservation reservation, AttemptDecision decision, BilledTokens estimated, int statusCode, ErrorCode errorCode)
    {
        if (decision.Budget == AttemptBudget.Release)
        {
            await ReleaseAsync(call, reservation, Log(call, statusCode, errorCode));
            return;
        }

        var cost = call.Target is { } target ? prices.CostUsd(target, estimated) : null;
        await SettleAsync(
            call, reservation, estimated.Total, Log(call, statusCode, errorCode, estimated, usageEstimated: true, cost));
        if (call.Target is { } billedTarget)
        {
            RecordBilled(call, billedTarget, estimated);
        }
    }

    /// <summary>
    /// An attempt the provider may have billed, before a fallback: settled at the estimate without a log row; the
    /// request's row adds it up later (ADR-0003). A failure is counted like a failed settle, and the reservation stays.
    /// </summary>
    private async Task SettleBilledAttemptAsync(Call call, Reservation reservation, RouteTarget target, BilledTokens estimated)
    {
        try
        {
            await budget.SettleWithoutLogAsync(reservation, estimated.Total);
        }
        catch (Exception exception)
        {
            metrics.SettleFailed();
            LogBudgetWriteFailed(logger, exception, "settle", reservation.TenantId);
        }

        call.AddBilled(estimated, prices.CostUsd(target, estimated));
        RecordBilled(call, target, estimated);
    }

    /// <summary>Counts an attempt's billed tokens and cost under the provider and model that billed them.</summary>
    private void RecordBilled(Call call, RouteTarget target, BilledTokens tokens) =>
        metrics.UsageBilled(
            call.TenantName, target, tokens.Input, tokens.Output, prices.CostUsd(target, tokens), prices.HasPrice(target));

    /// <summary>
    /// A new reservation for the next target after an attempt was billed at the estimate (SPEC §5.4 step 2, ADR-0003).
    /// Either the reservation, or the answer that ends the request (its log row is written).
    /// </summary>
    private async Task<(Reservation? Reservation, IResult? Rejected)> ReserveAgainAsync(
        HttpContext context, Call call, TokenEstimate estimate)
    {
        var aborted = context.RequestAborted;
        Reservation? reservation;
        try
        {
            reservation = await budget.TryReserveAsync(call.TenantId, estimate.Total, aborted);
        }
        catch (OperationCanceledException) when (aborted.IsCancellationRequested)
        {
            await WriteLogAsync(call, Log(call, ClientClosedRequest, ClientDisconnected));
            return (null, Results.Empty);
        }
        catch (Exception exception) when (DatabaseFailures.IsDatabaseFailure(exception) || exception is OperationCanceledException)
        {
            LogReserveFailed(logger, exception);
            return (null, await RejectAsync(call, BudgetStoreUnavailable));
        }

        if (reservation is null)
        {
            // The attempts already billed stay counted; the budget is what stopped this request.
            return (null, await RejectOverBudgetAsync(context, call, estimate));
        }

        try
        {
            if (await budget.ReleaseIfAbortedAsync(reservation, Log(call, ClientClosedRequest, ClientDisconnected), aborted))
            {
                call.Written(ClientDisconnected);
                return (null, Results.Empty);
            }
        }
        catch (Exception exception)
        {
            call.Written(ClientDisconnected);
            ReleaseFailed(exception, reservation);
            return (null, Results.Empty);
        }

        return (reservation, null);
    }

    private async Task<IResult> RejectOverBudgetAsync(HttpContext context, Call call, TokenEstimate estimate)
    {
        BudgetLeft? left = null;
        try
        {
            left = await budget.ReadLeftAsync(call.TenantId, context.RequestAborted);
        }
        catch (Exception exception)
        {
            // Whatever went wrong, the refusal stands; only its message has no number.
            LogBudgetReadFailed(logger, exception);
        }

        context.Response.Headers.RetryAfter = SecondsUntilUtcMidnight();
        return await RejectAsync(call, new ApiError(
            StatusCodes.Status429TooManyRequests, "rate_limit_error", ErrorCode.BudgetExceeded,
            BudgetMessages.Exceeded(estimate, call.Limits, left)));
    }

    private async Task<IResult> RejectAsync(Call call, ApiError error)
    {
        await WriteLogAsync(call, Log(call, error.StatusCode, error.Code));
        return error.ToResult();
    }

    /// <summary>Writes a log row without a budget change; it is the request's outcome.</summary>
    private Task WriteLogAsync(Call call, RequestLog log)
    {
        call.Written(log);
        return logWriter.WriteAsync(log);
    }

    /// <summary>
    /// Settles and returns the remaining budget, or null if the statement failed. The provider did the work, so the
    /// client gets its answer either way; the failure is logged and counted, and the reservation stays (SPEC §5.4).
    /// </summary>
    private async Task<long?> SettleAsync(Call call, Reservation reservation, long actualTokens, RequestLog log)
    {
        call.Written(log);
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
    private async Task ReleaseAsync(Call call, Reservation reservation, RequestLog log)
    {
        call.Written(log);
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

    /// <summary>
    /// The request's one log row. <paramref name="billed"/> and <paramref name="costUsd"/> are the last attempt's; the
    /// row adds the attempts billed at the estimate before it (ADR-0003).
    /// </summary>
    private RequestLog Log(
        Call call,
        int statusCode,
        ErrorCode? errorCode,
        BilledTokens? billed = null,
        bool usageEstimated = false,
        decimal? costUsd = null,
        string? finishReason = null)
    {
        var tokens = (call.Billed, billed) switch
        {
            ({ } earlier, { } last) => new BilledTokens(
                Saturating.Add(earlier.Input, last.Input), Saturating.Add(earlier.Output, last.Output)),
            (var earlier, var last) => earlier ?? last,
        };
        // Unknown if any billed part has no price: a partial sum would look like the whole cost.
        var cost = billed is null ? call.BilledCost : call.Billed is null ? costUsd : call.BilledCost + costUsd;
        return new RequestLog
        {
            TenantId = call.TenantId,
            Alias = call.Alias,
            Provider = call.Target?.Provider,
            Model = call.Target?.Model,
            StatusCode = statusCode,
            ErrorCode = errorCode?.Value,
            PromptTokens = tokens?.Input,
            CompletionTokens = tokens?.Output,
            EstimatedTokens = call.Estimate,
            UsageEstimated = usageEstimated || call.Billed is not null,
            CostUsd = cost,
            LatencyMs = (int)Math.Min(int.MaxValue, timeProvider.GetElapsedTime(call.StartedAt).TotalMilliseconds),
            Attempts = call.Attempts,
            FallbackUsed = call.FallbackUsed,
            TraceId = call.TraceId,
            FinishReason = finishReason,
        };
    }

    /// <summary>
    /// <c>Retry-After</c> for <c>upstream_circuit_open</c>: the break duration, an upper bound on when a circuit lets a
    /// probe through (SPEC §5.1).
    /// </summary>
    private string BreakSeconds() =>
        Math.Max(1, (long)Math.Ceiling(options.Value.CircuitBreaker.BreakSeconds)).ToString(CultureInfo.InvariantCulture);

    /// <summary>Whole seconds until the next UTC midnight, when the daily budget resets; at least 1.</summary>
    private string SecondsUntilUtcMidnight()
    {
        var now = timeProvider.GetUtcNow();
        var midnight = new DateTimeOffset(now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero);
        var seconds = Math.Max(1, (long)Math.Ceiling((midnight - now).TotalSeconds));
        return seconds.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>What the log row needs to know about the request so far.</summary>
    private sealed class Call(Guid tenantId, string tenantName, long startedAt, RequestOutcome? outcome, string? traceId)
    {
        public string? TraceId { get; } = traceId;

        public Guid TenantId { get; } = tenantId;

        public string TenantName { get; } = tenantName;

        public long StartedAt { get; } = startedAt;

        /// <summary>Set once the model is known to be a configured alias; a client's string is never logged.</summary>
        public string? Alias { get; set; }

        public long? Estimate { get; set; }

        /// <summary>The completion limit that goes upstream: the client's or the cap.</summary>
        public CompletionLimits Limits { get; set; }

        /// <summary>The client sent no completion limit, so the alias's cap applies (ADR-0008).</summary>
        public bool CapApplied { get; set; }

        /// <summary>The target that was called; null while no upstream call was made.</summary>
        public RouteTarget? Target { get; set; }

        /// <summary>Upstream calls made; targets skipped because their circuit is open don't count (SPEC §5.1).</summary>
        public int Attempts { get; set; }

        /// <summary>The answer came from a target other than the alias's first (SPEC §5.1).</summary>
        public bool FallbackUsed { get; set; }

        /// <summary>Tokens of the attempts settled at the estimate before a fallback; null while there are none.</summary>
        public BilledTokens? Billed { get; private set; }

        /// <summary>Their cost; null as soon as one of them has no price.</summary>
        public decimal? BilledCost { get; private set; }

        /// <summary>The request's log row is being written: its error code is the <c>weir.requests</c> outcome.</summary>
        public void Written(RequestLog log)
        {
            if (outcome is not null)
            {
                outcome.Outcome = log.ErrorCode ?? RequestOutcome.Ok;
                outcome.Alias = log.Alias;
            }
        }

        /// <summary>The client left and its reservation was released: the row says <paramref name="errorCode"/>.</summary>
        public void Written(ErrorCode errorCode)
        {
            if (outcome is not null)
            {
                outcome.Outcome = errorCode.Value;
                outcome.Alias = Alias;
            }
        }

        public void AddBilled(BilledTokens tokens, decimal? cost)
        {
            BilledCost = Billed is null ? cost : BilledCost + cost;
            Billed = Billed is { } earlier
                ? new BilledTokens(Saturating.Add(earlier.Input, tokens.Input), Saturating.Add(earlier.Output, tokens.Output))
                : tokens;
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Upstream call to {Provider} got no response (timed out: {TimedOut}, request sent: {RequestSent})")]
    private static partial void LogUpstreamFailed(
        ILogger logger, Exception? exception, string provider, bool timedOut, bool requestSent);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Overall deadline expired during the call to {Provider} (request sent: {RequestSent}); answering 502")]
    private static partial void LogDeadlineExpired(ILogger logger, string provider, bool requestSent);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Upstream {Provider} answered {StatusCode} with a body that couldn't be read")]
    private static partial void LogUpstreamUnreadable(ILogger logger, Exception? exception, string provider, int statusCode);

    [LoggerMessage(
        Level = LogLevel.Warning, EventName = "provider_config_error",
        Message = "provider_config_error: {Provider} answered {StatusCode} for model {Model}; check its key, model id and BaseUrl")]
    private static partial void LogProviderConfigError(ILogger logger, string provider, string model, int statusCode);

    [LoggerMessage(Level = LogLevel.Information, Message = "Skipped {Provider}: its circuit is open")]
    private static partial void LogCircuitOpen(ILogger logger, string provider);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Upstream {Provider} answered {StatusCode}")]
    private static partial void LogUpstreamStatus(ILogger logger, string provider, int statusCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Upstream {Provider} answered {StatusCode} with a body that isn't a JSON object")]
    private static partial void LogUpstreamInvalidResponse(ILogger logger, string provider, int statusCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read the remaining budget for a refusal's message")]
    private static partial void LogBudgetReadFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not reserve budget; answering 503")]
    private static partial void LogReserveFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Could not {Operation} a reservation of tenant {TenantId}; it stays in place and its log row is missing")]
    private static partial void LogBudgetWriteFailed(ILogger logger, Exception exception, string operation, Guid tenantId);
}
