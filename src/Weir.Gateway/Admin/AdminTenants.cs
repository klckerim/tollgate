using Microsoft.EntityFrameworkCore;
using Weir.Gateway.Budget;
using Weir.Gateway.Data;

namespace Weir.Gateway.Admin;

/// <summary>
/// <c>GET /admin/tenants</c> (SPEC §14.4): every tenant, active or not, with today's budget. "Today" is the UTC date on
/// the gateway's clock, the same day a new reservation counts against, so after midnight yesterday's usage is gone from
/// here as it is from the budget. Returns the fixed field list of <see cref="AdminTenantRow"/>: no key or key hash.
/// </summary>
public static class AdminTenants
{
    public static RouteGroupBuilder MapAdminTenants(this RouteGroupBuilder admin)
    {
        admin.MapGet("/tenants", ListAsync);
        return admin;
    }

    private static async Task<IResult> ListAsync(WeirDbContext db, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        var day = BudgetStore.UtcToday(timeProvider);
        var rows = await (
                from t in db.Tenants.AsNoTracking()
                join u in db.DailyUsage.AsNoTracking().Where(u => u.Day == day) on t.Id equals u.TenantId into usage
                from u in usage.DefaultIfEmpty()
                orderby t.Name, t.Id
                select new
                {
                    t.Id,
                    t.Name,
                    t.KeyPrefix,
                    t.IsActive,
                    t.RpmLimit,
                    t.DailyTokenLimit,
                    t.AllowedAliases,
                    UsedTokens = (long?)u.UsedTokens,
                    ReservedTokens = (long?)u.ReservedTokens,
                })
            .ToListAsync(cancellationToken);

        var items = rows.Select(r =>
        {
            var used = r.UsedTokens ?? 0;
            var reserved = r.ReservedTokens ?? 0;
            return new AdminTenantRow(
                r.Id, r.Name, r.KeyPrefix, r.IsActive, r.RpmLimit, r.DailyTokenLimit, r.AllowedAliases, day,
                used, reserved, Remaining(r.DailyTokenLimit, used, reserved));
        }).ToList();

        return TypedResults.Ok(new AdminTenantList(items));
    }

    /// <summary>
    /// max(0, limit − used − reserved), as <c>x-weir-budget-remaining</c>. In decimal: <c>used_tokens</c> saturates at
    /// <see cref="long.MaxValue"/>, so the difference can leave the range of a long.
    /// </summary>
    public static long Remaining(long limit, long used, long reserved) =>
        (long)Math.Max(0m, (decimal)limit - used - reserved);
}

public sealed record AdminTenantList(IReadOnlyList<AdminTenantRow> Items);

/// <summary>A tenant as the Console sees it (SPEC §14.4). The field list is fixed; adding a field is a SPEC change.</summary>
public sealed record AdminTenantRow(
    Guid Id,
    string Name,
    string KeyPrefix,
    bool IsActive,
    int RpmLimit,
    long DailyTokenLimit,
    IReadOnlyList<string> AllowedAliases,
    DateOnly Day,
    long UsedTokens,
    long ReservedTokens,
    long RemainingTokens);
