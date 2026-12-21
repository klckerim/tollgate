using System.Collections.Frozen;

namespace Tollgate.Gateway.Auth;

/// <summary>The tenant behind the request's API key, as cached by <see cref="TenantCache"/>.</summary>
public sealed record AuthenticatedTenant(
    Guid Id,
    string Name,
    long DailyTokenLimit,
    int RpmLimit,
    FrozenSet<string> AllowedAliases);

public static class AuthenticatedTenantExtensions
{
    /// <summary>The authenticated tenant; only call this on endpoints that require authorization.</summary>
    public static AuthenticatedTenant GetTenant(this HttpContext context) =>
        context.Features.Get<AuthenticatedTenant>()
        ?? throw new InvalidOperationException("The request has no authenticated tenant.");
}
