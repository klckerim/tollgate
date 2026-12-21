using Microsoft.Extensions.Options;

namespace Tollgate.Gateway.Routing;

public static class RoutingExtensions
{
    public static TBuilder AddAliasRouting<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        builder.Services.AddOptions<GatewayOptions>()
            .Bind(builder.Configuration.GetSection(GatewayOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<GatewayOptions>, GatewayOptionsValidator>();
        builder.Services.AddSingleton<AliasCatalog>();
        return builder;
    }
}
