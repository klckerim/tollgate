namespace Weir.Gateway.Endpoints;

public static class V1Endpoints
{
    private static readonly PathString Prefix = new("/v1");

    /// <summary>
    /// True for <c>/v1</c> and below. API keys are looked up, and requests rate-limited, only on these paths, so every
    /// key lookup has passed the per-IP limiter first (SPEC §5.3).
    /// </summary>
    public static bool IsV1Path(PathString path) => path.StartsWithSegments(Prefix);

    /// <summary>The OpenAI-compatible API under <c>/v1</c>; every route requires a valid tenant API key.</summary>
    public static IEndpointRouteBuilder MapV1Endpoints(this IEndpointRouteBuilder app)
    {
        app.MapGroup(Prefix.Value!)
            .RequireAuthorization()
            .MapModels()
            .MapChatCompletions();

        return app;
    }
}
