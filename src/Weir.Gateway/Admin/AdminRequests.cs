using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Primitives;
using Weir.Gateway.Data;
using Weir.Gateway.Endpoints;

namespace Weir.Gateway.Admin;

/// <summary>
/// <c>GET /admin/requests</c> (SPEC §14.4): <c>request_log</c> rows newest first, with the tenant's name, filtered and
/// paged by <c>id</c>. Returns the fixed field list of <see cref="AdminRequestRow"/> and nothing else: no content, no
/// key, key prefix or key hash.
/// </summary>
public static class AdminRequests
{
    public const int DefaultLimit = 50;

    public const int MaxLimit = 200;

    public const string OutcomeOk = "ok";

    public const string OutcomeError = "error";

    /// <summary>
    /// The error codes Weir itself writes to <c>request_log.error_code</c>: SPEC §5.1's codes, plus
    /// <c>upstream_client_error</c> and the log-only <c>client_disconnected</c> (§5.6).
    /// </summary>
    public static readonly IReadOnlySet<string> ErrorCodes = new HashSet<string>(StringComparer.Ordinal)
    {
        "invalid_request",
        "stream_not_supported",
        "invalid_api_key",
        "model_not_allowed",
        "model_not_found",
        "request_timeout",
        "payload_too_large",
        "rate_limited",
        "budget_exceeded",
        "internal_error",
        "upstream_unavailable",
        "upstream_invalid_response",
        "upstream_circuit_open",
        "server_overloaded",
        "service_unavailable",
        ChatCompletionHandler.UpstreamClientError,
        "client_disconnected",
    };

    public static RouteGroupBuilder MapAdminRequests(this RouteGroupBuilder admin)
    {
        admin.MapGet("/requests", ListAsync);
        return admin;
    }

    private static async Task<IResult> ListAsync(HttpRequest request, WeirDbContext db)
    {
        if (!AdminRequestQuery.TryParse(request.Query, out var query, out var error))
        {
            return OpenAiErrors.Result(StatusCodes.Status400BadRequest, "invalid_request_error", "invalid_request", error);
        }

        var rows = db.RequestLog.AsNoTracking();
        if (query.TenantId is { } tenantId)
        {
            rows = rows.Where(l => l.TenantId == tenantId);
        }

        if (query.TraceId is { } traceId)
        {
            rows = rows.Where(l => l.TraceId == traceId);
        }

        rows = query.Outcome switch
        {
            null => rows,
            OutcomeOk => rows.Where(l => l.ErrorCode == null),
            OutcomeError => rows.Where(l => l.ErrorCode != null),
            var code => rows.Where(l => l.ErrorCode == code),
        };

        if (query.Before is { } before)
        {
            rows = rows.Where(l => l.Id < before);
        }

        // One row more than the page tells whether another page exists, without a count. Paging by id returns every
        // committed row once; on a live log a row whose insert commits after a later id was read can fall behind the
        // cursor (identity ids are handed out before commit). Acceptable for an operator view.
        var page = await rows
            .Join(db.Tenants, l => l.TenantId, t => t.Id, (l, t) => new { Log = l, TenantName = t.Name })
            .OrderByDescending(x => x.Log.Id)
            .Take(query.Limit + 1)
            .Select(x => new AdminRequestRow(
                x.Log.Id,
                x.Log.CreatedAt,
                x.Log.TenantId,
                x.TenantName,
                x.Log.Alias,
                x.Log.Provider,
                x.Log.Model,
                x.Log.StatusCode,
                x.Log.ErrorCode,
                x.Log.PromptTokens,
                x.Log.CompletionTokens,
                x.Log.EstimatedTokens,
                x.Log.UsageEstimated,
                x.Log.CostUsd,
                x.Log.LatencyMs,
                x.Log.Attempts,
                x.Log.FallbackUsed,
                x.Log.TraceId))
            .ToListAsync(request.HttpContext.RequestAborted);

        long? nextBefore = null;
        if (page.Count > query.Limit)
        {
            page.RemoveAt(page.Count - 1);
            nextBefore = page[^1].Id;
        }

        return TypedResults.Ok(new AdminRequestPage(page, nextBefore));
    }
}

/// <summary>The validated query of <c>GET /admin/requests</c>.</summary>
public sealed record AdminRequestQuery(Guid? TenantId, string? Outcome, string? TraceId, long? Before, int Limit)
{
    public static bool TryParse(IQueryCollection query, out AdminRequestQuery result, out string error)
    {
        result = new AdminRequestQuery(null, null, null, null, AdminRequests.DefaultLimit);

        if (!TrySingle(query, "tenantId", out var tenantIdText, out error)
            || !TrySingle(query, "outcome", out var outcome, out error)
            || !TrySingle(query, "traceId", out var traceId, out error)
            || !TrySingle(query, "before", out var beforeText, out error)
            || !TrySingle(query, "limit", out var limitText, out error))
        {
            return false;
        }

        Guid? tenantId = null;
        if (tenantIdText is not null)
        {
            if (!Guid.TryParseExact(tenantIdText, "D", out var parsed))
            {
                error = "'tenantId' must be a UUID.";
                return false;
            }

            tenantId = parsed;
        }

        if (outcome is not null
            && outcome != AdminRequests.OutcomeOk
            && outcome != AdminRequests.OutcomeError
            && !AdminRequests.ErrorCodes.Contains(outcome))
        {
            error = "'outcome' must be 'ok', 'error' or one of Weir's error codes.";
            return false;
        }

        if (traceId is not null)
        {
            if (!IsTraceId(traceId))
            {
                error = "'traceId' must be 32 lowercase hexadecimal digits.";
                return false;
            }

            // Every trace lookup is scoped to one tenant (SPEC §14.4).
            if (tenantId is null)
            {
                error = "'traceId' requires 'tenantId'.";
                return false;
            }
        }

        long? before = null;
        if (beforeText is not null)
        {
            if (!long.TryParse(beforeText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed < 1)
            {
                error = "'before' must be a positive integer.";
                return false;
            }

            before = parsed;
        }

        var limit = AdminRequests.DefaultLimit;
        if (limitText is not null
            && (!int.TryParse(limitText, NumberStyles.None, CultureInfo.InvariantCulture, out limit)
                || limit < 1
                || limit > AdminRequests.MaxLimit))
        {
            error = $"'limit' must be an integer from 1 to {AdminRequests.MaxLimit}.";
            return false;
        }

        result = new AdminRequestQuery(tenantId, outcome, traceId, before, limit);
        error = string.Empty;
        return true;
    }

    private static bool TrySingle(IQueryCollection query, string name, out string? value, out string error)
    {
        value = null;
        error = string.Empty;
        if (!query.TryGetValue(name, out StringValues values))
        {
            return true;
        }

        if (values.Count != 1)
        {
            error = $"'{name}' must be given at most once.";
            return false;
        }

        value = values[0];
        return true;
    }

    private static bool IsTraceId(string value) =>
        value.Length == 32 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}

/// <summary>One <c>/admin/requests</c> page; <see cref="NextBefore"/> is null on the last page.</summary>
public sealed record AdminRequestPage(IReadOnlyList<AdminRequestRow> Items, long? NextBefore);

/// <summary>A <c>request_log</c> row as the Console sees it. The field list is fixed by SPEC §14.4.</summary>
public sealed record AdminRequestRow(
    long Id,
    DateTimeOffset CreatedAt,
    Guid TenantId,
    string TenantName,
    string? Alias,
    string? Provider,
    string? Model,
    int StatusCode,
    string? ErrorCode,
    long? PromptTokens,
    long? CompletionTokens,
    long? EstimatedTokens,
    bool UsageEstimated,
    decimal? CostUsd,
    int LatencyMs,
    int Attempts,
    bool FallbackUsed,
    string? TraceId);
