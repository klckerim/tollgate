using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Weir.Gateway.Data;
using Weir.Gateway.Providers;

namespace Weir.Tests.Infrastructure;

/// <summary>
/// Hosts the gateway in memory against the given database. Pass <see cref="UnreachableDatabase"/> for tests that
/// don't need one, or null to leave the connection string unset. <paramref name="settings"/> are configuration
/// overrides; <paramref name="timeProvider"/> replaces the app's clock; <paramref name="providers"/> replaces the
/// network handler of each named provider client, so no request leaves the process.
/// </summary>
public sealed class WeirAppFactory(
    string? connectionString,
    IReadOnlyDictionary<string, string?>? settings = null,
    TimeProvider? timeProvider = null,
    IReadOnlyDictionary<string, FakeProvider>? providers = null) : WebApplicationFactory<Program>
{
    /// <summary>Nothing listens on port 1, so connecting fails at once.</summary>
    public const string UnreachableDatabase = "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=1";

    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(10);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Not Development: that would load the developer's user-secrets, including a real connection string.
        builder.UseEnvironment("Testing");
        // Tests own their whole route table. The shipped appsettings.json has real aliases, and configuration merges
        // arrays by index, so its second `writer` target would leak into a test's one-target `writer`.
        // ShippedConfigurationTests checks the shipped file instead.
        builder.ConfigureAppConfiguration((_, config) =>
        {
            foreach (var json in config.Sources.OfType<JsonConfigurationSource>().ToList())
            {
                config.Sources.Remove(json);
            }
        });
        // Empty rather than null, so it also overrides a ConnectionStrings__weir environment variable.
        builder.UseSetting($"ConnectionStrings:{DataExtensions.ConnectionName}", connectionString ?? string.Empty);
        builder.UseSetting("Database:MigrationRetryDelay", "00:00:00.200");
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureTestServices(services =>
        {
            if (timeProvider is not null)
            {
                services.AddSingleton(timeProvider);
            }

            foreach (var (name, provider) in providers ?? new Dictionary<string, FakeProvider>())
            {
                services.AddHttpClient(ProviderClients.ClientName(name))
                    .ConfigurePrimaryHttpMessageHandler(() => provider)
                    // The fake is shared by the test; don't let the factory dispose it with a handler rotation.
                    .SetHandlerLifetime(Timeout.InfiniteTimeSpan);
            }
        });
    }

    /// <summary>Creates a client once <c>/health/ready</c> reports healthy (migrations applied).</summary>
    public async Task<HttpClient> CreateReadyClientAsync(CancellationToken cancellationToken)
    {
        var client = CreateClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ReadyTimeout);

        try
        {
            while (true)
            {
                using var response = await client.GetAsync("/health/ready", timeout.Token);
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    return client;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            client.Dispose();
            throw new TimeoutException($"The gateway did not become ready within {ReadyTimeout}.");
        }
    }
}
