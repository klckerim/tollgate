using System.Net;
using Microsoft.EntityFrameworkCore;
using Tollgate.Tests.Infrastructure;

namespace Tollgate.Tests.Integration;

public sealed class HealthEndpointTests(PostgresFixture postgres)
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Live_health_check_returns_200()
    {
        // Liveness must not depend on the database, or a slow database would get the replica restarted.
        await using var app = new TollgateAppFactory(TollgateAppFactory.UnreachableDatabase);
        using var client = app.CreateClient();

        using var response = await client.GetAsync("/health/live", CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Ready_health_check_returns_503_while_the_database_is_unreachable()
    {
        await using var app = new TollgateAppFactory(TollgateAppFactory.UnreachableDatabase);
        using var client = app.CreateClient();

        using var response = await client.GetAsync("/health/ready", CancellationToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task Startup_applies_migrations_and_then_reports_ready()
    {
        var connectionString = await postgres.CreateEmptyDatabaseAsync(CancellationToken);
        await using var app = new TollgateAppFactory(connectionString);

        using var client = await app.CreateReadyClientAsync(CancellationToken);

        await using var db = PostgresFixture.CreateDbContext(connectionString);
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(CancellationToken));
        Assert.NotEmpty(await db.Database.GetAppliedMigrationsAsync(CancellationToken));
    }

    [Fact]
    public async Task Startup_succeeds_against_an_already_migrated_database()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        await using var app = new TollgateAppFactory(connectionString);

        using var client = await app.CreateReadyClientAsync(CancellationToken);

        using var response = await client.GetAsync("/health/ready", CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public void Startup_fails_with_an_invalid_route_table()
    {
        using var app = new TollgateAppFactory(TollgateAppFactory.UnreachableDatabase, new Dictionary<string, string?>
        {
            ["Tollgate:Aliases:fast:0:Provider"] = "nowhere",
            ["Tollgate:Aliases:fast:0:Model"] = "m",
        });

        var exception = Assert.ThrowsAny<Exception>(() => app.CreateClient());

        Assert.Contains("'nowhere' is not configured", exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Startup_fails_without_a_connection_string()
    {
        using var app = new TollgateAppFactory(connectionString: null);

        var exception = Assert.Throws<InvalidOperationException>(() => app.CreateClient());

        Assert.Contains("ConnectionStrings:tollgate", exception.Message, StringComparison.Ordinal);
    }
}
