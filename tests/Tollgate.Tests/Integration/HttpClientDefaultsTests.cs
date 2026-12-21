using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Tollgate.Tests.Infrastructure;

namespace Tollgate.Tests.Integration;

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
        await using var factory = new TollgateAppFactory(TollgateAppFactory.UnreachableDatabase);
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
