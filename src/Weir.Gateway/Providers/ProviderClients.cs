using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Options;
using Polly;
using Polly.CircuitBreaker;
using Weir.Gateway.Routing;

namespace Weir.Gateway.Providers;

public static class ProviderClients
{
    /// <summary>The named <see cref="HttpClient"/> of a provider.</summary>
    public static string ClientName(string provider) => $"provider-{provider.ToLowerInvariant()}";

    /// <summary>The key of a provider's resilience pipeline (its circuit breaker).</summary>
    public static string PipelineKey(string provider) => $"provider-{provider.ToLowerInvariant()}";

    /// <summary>
    /// One named client per configured provider (SPEC §5.5): no <c>HttpClient.Timeout</c> (<see cref="ProviderForwarder"/> applies
    /// the per-attempt timeout; the resilience pipeline holds only the circuit breaker), redirects not followed, responses decompressed so
    /// <c>usage</c> can be read and capped at <see cref="GatewayOptions.MaxResponseBodyBytes"/>, no cookies. Default headers are the allow-list's fixed part; nothing from the client is copied.
    /// </summary>
    public static TBuilder AddProviderClients<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        var userAgent = new ProductInfoHeaderValue("Weir", typeof(ProviderClients).Assembly.GetName().Version?.ToString(3));
        // Names come from configuration at startup; everything else is read from the validated options.
        var providers = builder.Configuration.GetSection($"{GatewayOptions.SectionName}:Providers").GetChildren();
        foreach (var provider in providers)
        {
            var name = provider.Key;
            builder.Services.AddHttpClient(ClientName(name))
                .ConfigureHttpClient((services, client) =>
                {
                    // From the validated options, so the client and the validator can't disagree.
                    var options = services.GetRequiredService<IOptions<GatewayOptions>>().Value;
                    client.BaseAddress = ProviderOptions.NormalizeBaseUrl(options.Providers[name].BaseUrl);
                    client.Timeout = Timeout.InfiniteTimeSpan;
                    client.MaxResponseContentBufferSize = options.MaxResponseBodyBytes;
                    client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    client.DefaultRequestHeaders.UserAgent.Add(userAgent);
                })
                .ConfigurePrimaryHttpMessageHandler(services => new SocketsHttpHandler
                {
                    // A stuck connect fails fast and falls back instead of using up the attempt (SPEC §5.5).
                    ConnectTimeout = services.GetRequiredService<IOptions<GatewayOptions>>().Value.Timeouts.Connect,
                    AllowAutoRedirect = false,
                    AutomaticDecompression = DecompressionMethods.All,
                    // One handler serves every tenant: a provider's Set-Cookie must not be replayed for others.
                    UseCookies = false,
                });

            // The breaker wraps the whole attempt, timeout included, and counts what SPEC §5.5's table marks
            // (ProviderForwarder.IsBreakerFailure). Never a retry: falling back to the next target is the only one.
            builder.Services.AddResiliencePipeline<string, AttemptResult>(PipelineKey(name), (pipeline, context) =>
            {
                var breaker = context.ServiceProvider.GetRequiredService<IOptions<GatewayOptions>>().Value.CircuitBreaker;
                pipeline.TimeProvider = context.ServiceProvider.GetRequiredService<TimeProvider>();
                pipeline.AddCircuitBreaker(new CircuitBreakerStrategyOptions<AttemptResult>
                {
                    FailureRatio = breaker.FailureRatio,
                    SamplingDuration = TimeSpan.FromSeconds(breaker.SamplingSeconds),
                    MinimumThroughput = breaker.MinimumThroughput,
                    BreakDuration = TimeSpan.FromSeconds(breaker.BreakSeconds),
                    // A bug in Weir (an exception) is not the provider's failure.
                    ShouldHandle = args => ValueTask.FromResult(
                        args.Outcome.Result is { } result && ProviderForwarder.IsBreakerFailure(result)),
                });
            });
        }

        builder.Services.AddSingleton<ProviderForwarder>();
        builder.Services.AddHostedService<ProviderHandlerReport>();
        return builder;
    }
}
