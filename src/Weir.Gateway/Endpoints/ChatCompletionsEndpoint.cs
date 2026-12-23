using Weir.Gateway.RateLimiting;

namespace Weir.Gateway.Endpoints;

public static class ChatCompletionsEndpoint
{
    public static TBuilder AddChatCompletions<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        builder.Services.AddScoped<ChatCompletionHandler>();
        return builder;
    }

    /// <summary><c>POST /v1/chat/completions</c> (SPEC §5.1).</summary>
    public static RouteGroupBuilder MapChatCompletions(this RouteGroupBuilder v1)
    {
        v1.MapPost("/chat/completions", (HttpContext context, ChatCompletionHandler handler) => handler.HandleAsync(context))
            .WithMetadata(ConcurrencyLimitedMetadata.Instance);
        return v1;
    }
}
