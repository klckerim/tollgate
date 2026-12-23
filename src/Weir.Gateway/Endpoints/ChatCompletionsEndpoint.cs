using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;
using Weir.Gateway.RateLimiting;
using Weir.Gateway.Routing;

namespace Weir.Gateway.Endpoints;

public static class ChatCompletionsEndpoint
{
    public static TBuilder AddChatCompletions<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        builder.Services.AddScoped<ChatCompletionHandler>();
        // Kestrel reads its options from DI, so its minimum body rate comes from Weir's configuration (SPEC §5.3).
        builder.Services.AddOptions<KestrelServerOptions>()
            .Configure<IOptions<GatewayOptions>>((kestrel, gateway) => kestrel.Limits.MinRequestBodyDataRate = new MinDataRate(
                gateway.Value.Timeouts.MinRequestBodyBytesPerSecond, KestrelGracePeriod));
        return builder;
    }

    // Kestrel's own default grace period: a connection gets this long before its rate is checked.
    private static readonly TimeSpan KestrelGracePeriod = TimeSpan.FromSeconds(5);

    /// <summary><c>POST /v1/chat/completions</c> (SPEC §5.1).</summary>
    public static RouteGroupBuilder MapChatCompletions(this RouteGroupBuilder v1)
    {
        v1.MapPost("/chat/completions", (HttpContext context, ChatCompletionHandler handler) => handler.HandleAsync(context))
            .WithMetadata(ConcurrencyLimitedMetadata.Instance);
        return v1;
    }
}
