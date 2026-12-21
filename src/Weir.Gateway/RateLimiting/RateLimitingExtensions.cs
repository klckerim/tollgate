using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using Weir.Gateway.Auth;
using Weir.Gateway.Endpoints;
using Weir.Gateway.Usage;

namespace Weir.Gateway.RateLimiting;

public static class RateLimitingExtensions
{
    public static TBuilder AddRateLimiting<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        builder.Services.AddOptions<IpRateLimitOptions>()
            .Bind(builder.Configuration.GetSection(IpRateLimitOptions.SectionName))
            .Validate(o => o.PermitsPerMinute > 0, $"{IpRateLimitOptions.SectionName}:PermitsPerMinute must be positive.")
            .ValidateOnStart();
        builder.Services.AddOptions<ForwardedHeadersSettings>()
            .Bind(builder.Configuration.GetSection(ForwardedHeadersSettings.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<ForwardedHeadersSettings>, ForwardedHeadersSettingsValidator>();

        builder.Services.AddSingleton<ClientIpRateLimiter>();
        builder.Services.AddSingleton<TenantRateLimiter>();
        return builder;
    }

    /// <summary>
    /// When <c>Weir:ForwardedHeaders:Enabled</c>, applies <c>X-Forwarded-For</c> / <c>X-Forwarded-Proto</c> from the
    /// configured proxies only; place it first. The framework's loopback defaults are cleared, so nothing is trusted
    /// that configuration doesn't list.
    /// </summary>
    public static IApplicationBuilder UseTrustedForwardedHeaders(this IApplicationBuilder app)
    {
        var settings = app.ApplicationServices.GetRequiredService<IOptions<ForwardedHeadersSettings>>().Value;
        if (!settings.Enabled)
        {
            return app;
        }

        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
            ForwardLimit = settings.ForwardLimit,
        };
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        foreach (var network in settings.KnownNetworks)
        {
            options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network));
        }

        return app.UseForwardedHeaders(options);
    }

    /// <summary>The per-IP limiter on <c>/v1/*</c>; place it before authentication. Health probes are not limited.</summary>
    public static IApplicationBuilder UseClientIpRateLimit(this IApplicationBuilder app)
    {
        var limiter = app.ApplicationServices.GetRequiredService<ClientIpRateLimiter>();
        return app.Use(async (context, next) =>
        {
            if (V1Endpoints.IsV1Path(context.Request.Path))
            {
                using var lease = limiter.Acquire(context);
                if (!lease.IsAcquired)
                {
                    await RateLimitRejection.WriteAsync(
                        context, lease, TokenBuckets.Period(limiter.PermitsPerMinute), RequestOutcome.IpRateLimited);
                    return;
                }
            }

            await next(context);
        });
    }

    /// <summary>
    /// The per-tenant limiter; place it after authorization. Only <c>/v1/*</c> is limited (only there is a tenant
    /// authenticated); health probes are never throttled.
    /// </summary>
    public static IApplicationBuilder UseTenantRateLimit(this IApplicationBuilder app)
    {
        var limiter = app.ApplicationServices.GetRequiredService<TenantRateLimiter>();
        return app.Use(async (context, next) =>
        {
            if (V1Endpoints.IsV1Path(context.Request.Path) && context.Features.Get<AuthenticatedTenant>() is { } tenant)
            {
                using var lease = limiter.Acquire(tenant);
                if (!lease.IsAcquired)
                {
                    await RateLimitRejection.WriteAsync(
                        context, lease, TokenBuckets.Period(tenant.RpmLimit), RateLimitRejection.RateLimited);
                    return;
                }
            }

            await next(context);
        });
    }
}
