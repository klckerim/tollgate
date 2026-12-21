using Microsoft.AspNetCore.Authentication;

namespace Tollgate.Gateway.Auth;

public static class AuthExtensions
{
    public static TBuilder AddAuth<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        builder.Services.AddOptions<TenantCacheOptions>()
            .Bind(builder.Configuration.GetSection(TenantCacheOptions.SectionName))
            .Validate(o => o.TtlSeconds > 0 && o.NegativeTtlSeconds > 0 && o.NegativeSizeLimit > 0,
                $"{TenantCacheOptions.SectionName}: TtlSeconds, NegativeTtlSeconds and NegativeSizeLimit must be positive.")
            .ValidateOnStart();

        builder.Services.AddSingleton<TenantCache>();
        builder.Services.AddAuthentication(ApiKeyAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(ApiKeyAuthenticationHandler.SchemeName, null);
        builder.Services.AddAuthorization();

        return builder;
    }
}
