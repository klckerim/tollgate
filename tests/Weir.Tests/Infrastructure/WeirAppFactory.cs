using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Weir.Gateway.Data;
using Weir.Gateway.Providers;

namespace Weir.Tests.Infrastructure;

/// <summary>
/// Hosts the gateway in memory against the given database. Pass <see cref="UnreachableDatabase"/> for tests that
/// don't need one, or null to leave the connection string unset. <paramref name="settings"/> are configuration
/// overrides; <paramref name="timeProvider"/> replaces the app's clock; <paramref name="providers"/> replaces the
/// network handler of each named provider client, so no request leaves the process; <paramref name="configureServices"/>
/// runs last, for test-only services such as exporters.
/// </summary>
public sealed class WeirAppFactory(
    string? connectionString,
    IReadOnlyDictionary<string, string?>? settings = null,
    TimeProvider? timeProvider = null,
    IReadOnlyDictionary<string, FakeProvider>? providers = null,
    Action<IServiceCollection>? configureServices = null) : WebApplicationFactory<Program>
{
    /// <summary>Nothing listens on port 1, so connecting fails at once.</summary>
    public const string UnreachableDatabase = "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=1";

    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(10);

    private readonly HostStartupErrors _startupErrors = new();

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
        // In-process requests have no remote address, so every test request shares one per-IP partition; keep it out
        // of the way unless a test sets its own limit.
        builder.UseSetting("Weir:IpRateLimit:PermitsPerMinute", "1000000");
        // Burst tests (criterion 8) fire many requests at once; only the concurrency-limit tests set a small limit.
        builder.UseSetting("Weir:ConcurrencyLimit:MaxRequests", "1000000");
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IStartupFilter, TestPeerAddressStartupFilter>();
            services.AddSingleton<ILoggerProvider>(_startupErrors);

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

            configureServices?.Invoke(services);
        });
    }

    /// <summary>
    /// Starts the gateway expecting startup to fail; returns the thrown exception and the host's logged startup errors
    /// (see <see cref="HostStartupErrors"/> for why the thrown exception alone can hide the cause).
    /// </summary>
    public string StartupFailure() => _startupErrors.Describe(() => CreateClient());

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

/// <summary>
/// Test-only: sets the connection's remote address from <see cref="Header"/>, before any of the app's middleware, so
/// tests can act as distinct clients or as a proxy. TestServer leaves the remote address null otherwise.
/// </summary>
public sealed class TestPeerAddressStartupFilter : IStartupFilter
{
    public const string Header = "X-Test-Peer";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use((context, nextMiddleware) =>
        {
            if (context.Request.Headers.TryGetValue(Header, out var peer))
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(peer.ToString());
            }

            return nextMiddleware(context);
        });
        next(app);
    };
}
