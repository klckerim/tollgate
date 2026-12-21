namespace Tollgate.Gateway.Endpoints;

public static class V1Endpoints
{
    /// <summary>The OpenAI-compatible API under <c>/v1</c>; every route requires a valid tenant API key.</summary>
    public static IEndpointRouteBuilder MapV1Endpoints(this IEndpointRouteBuilder app)
    {
        app.MapGroup("/v1")
            .RequireAuthorization()
            .MapModels()
            .MapChatCompletions();

        return app;
    }
}
