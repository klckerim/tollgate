using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>
/// Guards SPEC §5.5: a chat completion must never be retried on the same provider, so the app's
/// HttpClient defaults must not add a retrying handler (as the Aspire ServiceDefaults template does).
/// </summary>
public sealed class HttpClientDefaultsTests
{
    [Fact]
    public async Task Http_clients_do_not_retry_failed_requests()
    {
        var upstream = new CountingHandler(HttpStatusCode.ServiceUnavailable);
        await using var factory = new WeirAppFactory(WeirAppFactory.UnreachableDatabase);
        await using var app = factory.WithWebHostBuilder(web => web.ConfigureTestServices(services =>
            services.AddHttpClient("probe").ConfigurePrimaryHttpMessageHandler(() => upstream)));
        var client = app.Services.GetRequiredService<IHttpClientFactory>().CreateClient("probe");

        using var response = await client.PostAsync(
            "http://upstream.test/v1/chat/completions",
            new StringContent("{}"),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(1, upstream.Calls);
    }

    [Fact]
    public async Task Startup_reports_each_provider_clients_real_handler_and_its_connect_timeout()
    {
        // Read back from the built handler chain, so a handler replaced elsewhere (ConfigureHttpClientDefaults,
        // service defaults) would show up here instead of the configured value.
        var settings = TestSettings.Gateway();
        settings["Weir:Timeouts:ConnectSeconds"] = "0.7";
        var recorder = new LogExportRecorder();
        await using var app = new WeirAppFactory(WeirAppFactory.UnreachableDatabase, settings, configureServices: recorder.AddTo);
        _ = app.Services;

        var reports = recorder.Records.Where(r => r.Category == "Weir.Gateway.Providers.ProviderHandlerReport").ToList();
        Assert.Equal(2, reports.Count);
        Assert.All(reports, report =>
        {
            Assert.Equal(LogLevel.Information, report.Level);
            Assert.Contains("SocketsHttpHandler behind", report.Text, StringComparison.Ordinal);
            Assert.Contains("ConnectTimeout 00:00:00.7000000", report.Text, StringComparison.Ordinal);
        });
        Assert.Contains(reports, r => r.Text.Contains("Provider primary client", StringComparison.Ordinal));
        Assert.Contains(reports, r => r.Text.Contains("Provider secondary client", StringComparison.Ordinal));
    }

    private sealed class CountingHandler(HttpStatusCode status) : HttpMessageHandler
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }
}
