using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Options;
using Tollgate.Gateway.Routing;

namespace Tollgate.Gateway.Providers;

public static class ProviderClients
{
    /// <summary>The named <see cref="HttpClient"/> of a provider.</summary>
    public static string ClientName(string provider) => $"provider-{provider.ToLowerInvariant()}";

    /// <summary>
    /// One named client per configured provider (SPEC §5.5): no <c>HttpClient.Timeout</c> (per-attempt timeouts and
    /// the circuit breaker come with the resilience pipeline), redirects not followed, responses decompressed so
    /// <c>usage</c> can be read and capped at <see cref="GatewayOptions.MaxResponseBodyBytes"/>, no cookies. Default headers are the allow-list's fixed part; nothing from the client is copied.
    /// </summary>
    public static TBuilder AddProviderClients<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        var userAgent = new ProductInfoHeaderValue("Tollgate", typeof(ProviderClients).Assembly.GetName().Version?.ToString(3));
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
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    AutomaticDecompression = DecompressionMethods.All,
                    // One handler serves every tenant: a provider's Set-Cookie must not be replayed for others.
                    UseCookies = false,
                });
        }

        builder.Services.AddSingleton<ProviderForwarder>();
        return builder;
    }
}
