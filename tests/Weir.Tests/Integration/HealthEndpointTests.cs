using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

public sealed class HealthEndpointTests(PostgresFixture postgres)
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Live_health_check_returns_200()
    {
        // Liveness must not depend on the database, or a slow database would get the replica restarted.
        await using var app = new WeirAppFactory(WeirAppFactory.UnreachableDatabase);
        using var client = app.CreateClient();

        using var response = await client.GetAsync("/health/live", CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Ready_health_check_returns_503_while_the_database_is_unreachable()
    {
        await using var app = new WeirAppFactory(WeirAppFactory.UnreachableDatabase);
        using var client = app.CreateClient();

        using var response = await client.GetAsync("/health/ready", CancellationToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task Startup_migration_retries_back_off_and_log_the_stack_only_once()
    {
        var recorder = new LogExportRecorder();
        var settings = new Dictionary<string, string?>
        {
            ["Database:MigrationRetryDelay"] = "00:00:00.050",
            ["Database:MigrationRetryMaxDelay"] = "00:00:00.200",
        };
        await using var app = new WeirAppFactory(WeirAppFactory.UnreachableDatabase, settings, configureServices: recorder.AddTo);
        _ = app.Services;

        var failures = await WaitForAsync(() => recorder.Records
            .Where(r => r.Category == "Weir.Gateway.Data.DatabaseMigrationService").Take(5).ToList(), count: 5);

        Assert.Equal(
            ["00:00:00.0500000", "00:00:00.1000000", "00:00:00.2000000", "00:00:00.2000000", "00:00:00.2000000"],
            failures.Select(f => Attribute(f, "RetryDelay")));
        Assert.Equal(LogLevel.Error, failures[0].Level);
        Assert.Contains("   at ", failures[0].Text, StringComparison.Ordinal);
        Assert.All(failures.Skip(1), f =>
        {
            Assert.Equal(LogLevel.Warning, f.Level);
            Assert.DoesNotContain("   at ", f.Text, StringComparison.Ordinal);
        });
    }

    private static string? Attribute(ExportedLog log, string name) =>
        log.Text.Split('\n').FirstOrDefault(line => line.StartsWith(name + "=", StringComparison.Ordinal))?[(name.Length + 1)..];

    private static async Task<List<ExportedLog>> WaitForAsync(Func<List<ExportedLog>> read, int count)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            var records = read();
            if (records.Count >= count)
            {
                return records;
            }

            await Task.Delay(20, timeout.Token);
        }
    }

    [Fact]
    public async Task Startup_applies_migrations_and_then_reports_ready()
    {
        var connectionString = await postgres.CreateEmptyDatabaseAsync(CancellationToken);
        await using var app = new WeirAppFactory(connectionString);

        using var client = await app.CreateReadyClientAsync(CancellationToken);

        await using var db = PostgresFixture.CreateDbContext(connectionString);
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(CancellationToken));
        Assert.NotEmpty(await db.Database.GetAppliedMigrationsAsync(CancellationToken));
    }

    [Fact]
    public async Task Startup_succeeds_against_an_already_migrated_database()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        await using var app = new WeirAppFactory(connectionString);

        using var client = await app.CreateReadyClientAsync(CancellationToken);

        using var response = await client.GetAsync("/health/ready", CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public void Startup_fails_with_an_invalid_route_table()
    {
        using var app = new WeirAppFactory(WeirAppFactory.UnreachableDatabase, new Dictionary<string, string?>
        {
            ["Weir:Aliases:fast:0:Provider"] = "nowhere",
            ["Weir:Aliases:fast:0:Model"] = "m",
        });

        var exception = Assert.ThrowsAny<Exception>(() => app.CreateClient());

        Assert.Contains("'nowhere' is not configured", exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Startup_fails_without_a_connection_string()
    {
        using var app = new WeirAppFactory(connectionString: null);

        var exception = Assert.Throws<InvalidOperationException>(() => app.CreateClient());

        Assert.Contains("ConnectionStrings:weir", exception.Message, StringComparison.Ordinal);
    }
}
