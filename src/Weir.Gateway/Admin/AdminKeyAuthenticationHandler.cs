using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Weir.Gateway.Auth;
using Weir.Gateway.Endpoints;

namespace Weir.Gateway.Admin;

/// <summary>The SHA-256 of the configured admin key, which presented keys are compared against.</summary>
public sealed class AdminKeyHash(IOptions<AdminOptions> options)
{
    private readonly byte[] _hash = SHA256.HashData(Encoding.UTF8.GetBytes(
        options.Value.ApiKey ?? throw new InvalidOperationException($"{AdminOptions.SectionName}:ApiKey is not set.")));

    /// <summary>
    /// Hashes both sides first, so the comparison is fixed-time and length-independent (SPEC §14.3).
    /// </summary>
    public bool Matches(string presented) =>
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(presented)), _hash);
}

/// <summary>
/// Authenticates <c>Authorization: Bearer &lt;admin key&gt;</c> on <c>/admin</c> only. Anything else gets a 401
/// <c>invalid_api_key</c> in the OpenAI shape (SPEC §14.3). Runs only through the admin policy, never as the default
/// scheme, so a tenant key isn't looked up here and the admin key means nothing on <c>/v1</c>.
/// </summary>
public sealed class AdminKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory loggerFactory,
    UrlEncoder encoder,
    AdminKeyHash adminKey)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, loggerFactory, encoder)
{
    public const string SchemeName = "AdminKey";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!AdminEndpoints.IsAdminPath(Request.Path))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        if (!BearerToken.TryGet(Request.Headers.Authorization.ToString(), out var key))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        if (!adminKey.Matches(key))
        {
            return Task.FromResult(AuthenticateResult.Fail("Invalid admin key."));
        }

        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "admin")], SchemeName);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Headers[HeaderNames.WWWAuthenticate] = "Bearer";
        return OpenAiErrors.WriteAsync(
            Context, StatusCodes.Status401Unauthorized, "authentication_error", ErrorCode.InvalidApiKey,
            "Missing or invalid admin key. Send it as 'Authorization: Bearer <admin key>'.");
    }
}
