namespace Weir.Gateway.Usage;

public static class UsageExtensions
{
    public static TBuilder AddUsage<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        builder.Services.AddSingleton<PriceList>();
        builder.Services.AddSingleton<WeirMetrics>();
        builder.Services.AddScoped<RequestLogWriter>();
        return builder;
    }
}
