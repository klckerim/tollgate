using Weir.Gateway.Auth;

namespace Weir.Gateway.RateLimiting;

public static class RateLimitingExtensions
{
    private static readonly PathString V1 = new("/v1");

    public static TBuilder AddRateLimiting<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        builder.Services.AddSingleton<TenantRateLimiter>();
        return builder;
    }

    /// <summary>
    /// The per-tenant limiter; place it after authorization. Only <c>/v1/*</c> is limited: a health probe that
    /// happens to carry a key still authenticates, but must never be throttled.
    /// </summary>
    public static IApplicationBuilder UseTenantRateLimit(this IApplicationBuilder app)
    {
        var limiter = app.ApplicationServices.GetRequiredService<TenantRateLimiter>();
        return app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments(V1) && context.Features.Get<AuthenticatedTenant>() is { } tenant)
            {
                using var lease = limiter.Acquire(tenant);
                if (!lease.IsAcquired)
                {
                    await RateLimitRejection.WriteAsync(context, lease, TokenBuckets.Period(tenant.RpmLimit));
                    return;
                }
            }

            await next(context);
        });
    }
}
