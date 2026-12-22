using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Weir.Gateway.Usage;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>
/// The OpenTelemetry wiring (SPEC §5.7): Weir's own meter and the database spans reach the exporters, not only a
/// MeterListener. Meters and activity sources are process-wide, so the assertions only check presence: an exporter
/// sees them only if this app's providers were told to listen.
/// </summary>
public sealed class TelemetryExportTests(PostgresFixture postgres)
{
    private const string CompletionBody = """
        {"id":"chatcmpl-1","object":"chat.completion","choices":[],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}
        """;

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Weir_metrics_and_database_spans_are_exported_through_OpenTelemetry()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        var key = await TestTenants.CreateAsync(connectionString, "demo", ["fast"], CancellationToken);
        var exportedMetrics = new LockedCollection<MetricSnapshot>();
        var exportedSpans = new LockedCollection<Activity>();
        var primary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = new WeirAppFactory(
            connectionString, TestSettings.Gateway(), providers: new Dictionary<string, FakeProvider> { ["primary"] = primary });
        await using var app = gateway.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.ConfigureOpenTelemetryMeterProvider(provider => provider.AddInMemoryExporter(exportedMetrics));
            services.ConfigureOpenTelemetryTracerProvider(provider => provider.AddInMemoryExporter(exportedSpans));
        }));
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);

        using var response = await client.PostAsync(
            "/v1/chat/completions",
            new StringContent(BudgetGateway.RequestBody, System.Text.Encoding.UTF8, "application/json"),
            CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(app.Services.GetRequiredService<MeterProvider>().ForceFlush(5_000));
        Assert.True(app.Services.GetRequiredService<TracerProvider>().ForceFlush(5_000));

        // Parallel tests keep exporting into the same collections (process-wide sources), so read one snapshot each.
        var metrics = exportedMetrics.Snapshot();
        var spans = exportedSpans.Snapshot();

        var exported = metrics.Select(m => m.Name).ToHashSet();
        Assert.Contains("weir.requests", exported);
        Assert.Contains("weir.tokens", exported);
        var duration = metrics.First(m => m.Name == "weir.upstream.duration");
        var bounds = new List<double>();
        foreach (var bucket in duration.MetricPoints[0].GetHistogramBuckets())
        {
            if (!double.IsPositiveInfinity(bucket.ExplicitBound))
            {
                bounds.Add(bucket.ExplicitBound);
            }
        }

        Assert.Equal(WeirMetrics.UpstreamDurationBuckets, bounds);
        Assert.Contains(spans, span => span.Source.Name == "Npgsql");

        // Nothing secret in the spans: neither key, nor the key's hash (the tenant lookup's parameter), nor headers.
        var keyHash = Convert.ToHexString(Weir.Gateway.Auth.ApiKeys.Hash(key));
        var secrets = new[] { key, "primary-provider-key", keyHash, "Bearer" };
        var values = spans
            .SelectMany(span => span.TagObjects.Select(tag => $"{tag.Key}={tag.Value}").Append(span.DisplayName))
            .ToList();
        foreach (var secret in secrets)
        {
            Assert.DoesNotContain(values, value => value.Contains(secret, StringComparison.OrdinalIgnoreCase));
        }
    }
}
