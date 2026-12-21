using OpenTelemetry.Metrics;

namespace Weir.Gateway.Usage;

public static class UsageExtensions
{
    public static TBuilder AddUsage<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        builder.Services.AddSingleton<PriceList>();
        builder.Services.AddSingleton<WeirMetrics>();
        // ServiceDefaults stays generic; the gateway adds its own meter, or none of its metrics leave the process.
        builder.Services.ConfigureOpenTelemetryMeterProvider(metrics => metrics.AddMeter(WeirMetrics.MeterName));
        builder.Services.AddScoped<RequestLogWriter>();
        return builder;
    }
}
