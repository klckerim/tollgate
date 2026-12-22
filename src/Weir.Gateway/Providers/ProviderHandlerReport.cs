using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using Weir.Gateway.Routing;

namespace Weir.Gateway.Providers;

/// <summary>
/// Logs, once at startup, the handler each provider client really ends up with: the primary handler's type and its
/// connection settings, read back from the built handler chain rather than from configuration. Proves that nothing
/// (service defaults, <c>ConfigureHttpClientDefaults</c>) replaced or wrapped the handler differently.
/// </summary>
internal sealed partial class ProviderHandlerReport(
    IHttpMessageHandlerFactory handlers,
    IOptionsMonitor<HttpClientFactoryOptions> factoryOptions,
    IOptions<GatewayOptions> options,
    ILogger<ProviderHandlerReport> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var provider in options.Value.Providers.Keys)
        {
            var name = ProviderClients.ClientName(provider);
            var chain = new List<string>();
            HttpMessageHandler? handler = handlers.CreateHandler(name);
            while (handler is DelegatingHandler delegating)
            {
                chain.Add(delegating.GetType().Name);
                handler = delegating.InnerHandler;
            }

            var lifetime = factoryOptions.Get(name).HandlerLifetime;
            if (handler is SocketsHttpHandler sockets)
            {
                var target = ProviderOptions.NormalizeBaseUrl(options.Value.Providers[provider].BaseUrl);
                var proxy = sockets.UseProxy ? (sockets.Proxy ?? HttpClient.DefaultProxy).GetProxy(target) : null;
                LogSocketsHandler(
                    provider, string.Join(" > ", chain), sockets.ConnectTimeout, sockets.PooledConnectionLifetime,
                    sockets.PooledConnectionIdleTimeout, sockets.KeepAlivePingDelay,
                    proxy is not null && proxy != target ? proxy.GetLeftPart(UriPartial.Authority) : "none", lifetime);
            }
            else
            {
                LogOtherHandler(provider, handler?.GetType().FullName ?? "null", string.Join(" > ", chain), lifetime);
            }
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Provider {Provider} client: SocketsHttpHandler behind [{Chain}]; ConnectTimeout {ConnectTimeout}, " +
            "PooledConnectionLifetime {PooledConnectionLifetime}, PooledConnectionIdleTimeout {PooledConnectionIdleTimeout}, " +
            "KeepAlivePingDelay {KeepAlivePingDelay}, proxy {Proxy}, factory HandlerLifetime {HandlerLifetime}")]
    private partial void LogSocketsHandler(
        string provider, string chain, TimeSpan connectTimeout, TimeSpan pooledConnectionLifetime,
        TimeSpan pooledConnectionIdleTimeout, TimeSpan keepAlivePingDelay, string proxy, TimeSpan handlerLifetime);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Provider {Provider} client: primary handler is {HandlerType}, not SocketsHttpHandler, behind [{Chain}]; " +
            "factory HandlerLifetime {HandlerLifetime}")]
    private partial void LogOtherHandler(string provider, string handlerType, string chain, TimeSpan handlerLifetime);
}
