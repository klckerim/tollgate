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

        builder.Services.AddOptions<ConcurrencyLimitOptions>()
            .Bind(builder.Configuration.GetSection(ConcurrencyLimitOptions.SectionName))
            .Validate(o => o.MaxRequests > 0, $"{ConcurrencyLimitOptions.SectionName}:MaxRequests must be positive.")
            .ValidateOnStart();

        builder.Services.AddSingleton<ClientIpRateLimiter>();
        builder.Services.AddSingleton<ChatCompletionConcurrencyLimiter>();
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

    /// <summary>
    /// The global concurrent-request limit (SPEC §5.3) on endpoints marked <see cref="ConcurrencyLimitedMetadata"/>
    /// (chat completions); place it after the per-tenant limiter. It runs before the endpoint reads the body or
    /// reserves budget, and the slot is held until the response has been written, so the limit bounds what each request
    /// buffers. A refused request gets <c>503 server_overloaded</c> and no <c>request_log</c> row; it is counted in
    /// <c>weir.requests</c> only.
    /// </summary>
    public static IApplicationBuilder UseChatCompletionConcurrencyLimit(this IApplicationBuilder app)
    {
        var limiter = app.ApplicationServices.GetRequiredService<ChatCompletionConcurrencyLimiter>();
        return app.Use(async (context, next) =>
        {
            if (context.GetEndpoint()?.Metadata.GetMetadata<ConcurrencyLimitedMetadata>() is null)
            {
                await next(context);
                return;
            }

            using var lease = limiter.Acquire();
            if (!lease.IsAcquired)
            {
                context.Response.Headers.RetryAfter = ServerOverloadedRetryAfterSeconds;
                await OpenAiErrors.WriteAsync(
                    context, StatusCodes.Status503ServiceUnavailable, "api_error", ServerOverloaded,
                    "The server is handling too many requests. Retry after the number of seconds in the Retry-After header.");
                return;
            }

            await next(context);
        });
    }

    /// <summary>The error code and <c>weir.requests</c> outcome of the concurrency limit.</summary>
    public const string ServerOverloaded = "server_overloaded";

    // A slot frees when any request in flight ends, so there is no real wait to announce: 1 s, the smallest value.
    private const string ServerOverloadedRetryAfterSeconds = "1";
}
