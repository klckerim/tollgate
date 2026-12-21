using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Tollgate.Gateway.Data;

namespace Tollgate.Tests.Infrastructure;

/// <summary>
/// Hosts the gateway in memory against the given database. Pass <see cref="UnreachableDatabase"/> for tests that
/// don't need one, or null to leave the connection string unset.
/// </summary>
public sealed class TollgateAppFactory(string? connectionString) : WebApplicationFactory<Program>
{
    /// <summary>Nothing listens on port 1, so connecting fails at once.</summary>
    public const string UnreachableDatabase = "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=1";

    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(10);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Not Development: that would load the developer's user-secrets, including a real connection string.
        builder.UseEnvironment("Testing");
        // Empty rather than null, so it also overrides a ConnectionStrings__tollgate environment variable.
        builder.UseSetting($"ConnectionStrings:{DataExtensions.ConnectionName}", connectionString ?? string.Empty);
        builder.UseSetting("Database:MigrationRetryDelay", "00:00:00.200");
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
