using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Weir.ServiceDefaults;

/// <summary>
/// Shared service defaults: OpenTelemetry and health checks.
/// </summary>
/// <remarks>
/// Unlike the Aspire ServiceDefaults template, this deliberately does not call
/// <c>ConfigureHttpClientDefaults(http => http.AddStandardResilienceHandler())</c>. The standard handler
/// retries, and Weir must never retry a chat completion on the same provider: it can bill twice
/// (SPEC §5.5). Provider clients get their own pipeline.
/// </remarks>
public static class ServiceDefaultsExtensions
{
    /// <summary>The experimental <c>System.Net</c> activity sources for connection setup (.NET 9+).</summary>
    public static readonly string[] ConnectionSetupSources =
    [
        "Experimental.System.Net.NameResolution",
        "Experimental.System.Net.Sockets",
        "Experimental.System.Net.Security",
        "Experimental.System.Net.Http.Connections",
    ];

    public static TBuilder AddServiceDefaults<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        builder.ConfigureOpenTelemetry();
        builder.AddDefaultHealthChecks();
        return builder;
    }

    private static void ConfigureOpenTelemetry<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
        });

        builder.Services.AddOpenTelemetry()
            .WithMetrics(metrics => metrics
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation())
            .WithTracing(tracing => tracing
                .AddSource(builder.Environment.ApplicationName)
                .AddAspNetCoreInstrumentation(options =>
                    // Probes run every few seconds; tracing them only adds noise and ingestion cost.
                    options.Filter = context => !context.Request.Path.StartsWithSegments("/health"))
                .AddHttpClientInstrumentation());

        if (builder.Environment.IsDevelopment())
        {
            // .NET's connection-setup spans (DNS, socket connect, TLS, wait_for_connection / connection_setup), to see
            // where an upstream call spends its time before the request is sent. Development only: one span per
            // connection step is too noisy, and the sources are marked experimental.
            builder.Services.AddOpenTelemetry().WithTracing(tracing => tracing.AddSource(ConnectionSetupSources));
        }

        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            builder.Services.AddOpenTelemetry().UseOtlpExporter();
        }
    }

    private static void AddDefaultHealthChecks<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        builder.Services.AddHealthChecks()
            .AddCheck("self", () => HealthCheckResult.Healthy(), [HealthCheckTags.Live]);
    }
}
