using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Weir.Gateway.Data;
using Weir.Gateway.Endpoints;

namespace Weir.Gateway.Auth;

/// <summary>
/// Authenticates <c>Authorization: Bearer wr_…</c> against <see cref="TenantCache"/>. Missing, malformed, unknown or
/// inactive keys get a 401 <c>invalid_api_key</c>; a database failure on a cache miss gets a 503 (SPEC §5.1, §5.2).
/// </summary>
public sealed partial class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory loggerFactory,
    UrlEncoder encoder,
    TenantCache tenantCache)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, loggerFactory, encoder)
{
    public const string SchemeName = "WeirApiKey";

    private bool _databaseUnavailable;

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        // Only /v1 is behind the per-IP limiter. A key sent anywhere else (a health probe, an unknown path) is ignored,
        // so it can't buy an unlimited database lookup.
        if (!V1Endpoints.IsV1Path(Request.Path))
        {
            return AuthenticateResult.NoResult();
        }

        if (!TryGetBearerToken(Request.Headers.Authorization.ToString(), out var key))
        {
            return AuthenticateResult.NoResult();
        }

        // Malformed keys are rejected without a lookup, so they can't fill the unknown-key cache either.
        if (!ApiKeys.HasValidFormat(key))
        {
            return AuthenticateResult.Fail("Malformed API key.");
        }

        AuthenticatedTenant? tenant;
        try
        {
            tenant = await tenantCache.FindAsync(ApiKeys.Hash(key), Context.RequestAborted);
        }
        catch (Exception exception) when (DatabaseFailures.IsDatabaseFailure(exception))
        {
            _databaseUnavailable = true;
            LogDatabaseUnavailable(Logger, exception);
            return AuthenticateResult.Fail("Database unavailable.");
        }

        if (tenant is null)
        {
            return AuthenticateResult.Fail("Unknown or inactive API key.");
        }

        Context.Features.Set(tenant);
        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, tenant.Id.ToString()), new Claim(ClaimTypes.Name, tenant.Name)],
            SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (_databaseUnavailable)
        {
            // Fail closed: without the tenant nothing may go upstream unmetered.
            return OpenAiErrors.WriteAsync(
                Context, StatusCodes.Status503ServiceUnavailable, "api_error", "service_unavailable",
                "The service is temporarily unavailable. Please retry.");
        }

        Response.Headers[HeaderNames.WWWAuthenticate] = "Bearer";
        return OpenAiErrors.WriteAsync(
            Context, StatusCodes.Status401Unauthorized, "authentication_error", "invalid_api_key",
            "Missing, invalid or inactive API key. Send it as 'Authorization: Bearer <key>'.");
    }

    private static bool TryGetBearerToken(string header, out string token)
    {
        const string Prefix = "Bearer ";
        if (header.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            token = header[Prefix.Length..].Trim();
            return token.Length > 0;
        }

        token = string.Empty;
        return false;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Tenant lookup failed: database unavailable")]
    private static partial void LogDatabaseUnavailable(ILogger logger, Exception exception);
}
