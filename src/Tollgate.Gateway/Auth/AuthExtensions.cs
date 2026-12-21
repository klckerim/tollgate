using Microsoft.AspNetCore.Authentication;

namespace Tollgate.Gateway.Auth;

public static class AuthExtensions
{
    public static TBuilder AddAuth<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        builder.Services.AddOptions<TenantCacheOptions>()
            .Bind(builder.Configuration.GetSection(TenantCacheOptions.SectionName))
            .Validate(o => o.TtlSeconds > 0 && o.NegativeTtlSeconds > 0 && o.NegativeSizeLimit > 0 && o.LookupTimeoutSeconds > 0,
                $"{TenantCacheOptions.SectionName}: all values must be positive.")
            .ValidateOnStart();

        builder.Services.AddSingleton<TenantCache>();
        builder.Services.AddAuthentication(ApiKeyAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(ApiKeyAuthenticationHandler.SchemeName, null);
        // Every endpoint needs a tenant unless it opts out (the health probes do), so a new route can't be
        // anonymous by accident.
        builder.Services.AddAuthorization(options => options.FallbackPolicy = options.DefaultPolicy);

        return builder;
    }
}
