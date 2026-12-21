using System.Net;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tollgate.Gateway.Auth;
using Tollgate.Tests.Infrastructure;

namespace Tollgate.Tests.Integration;

/// <summary>Tenant cache behaviour (SPEC §5.2): positive TTL, negative TTL and size limit, cache hits without a database.</summary>
public sealed class TenantCacheTests(PostgresFixture postgres)
{
    private static readonly Dictionary<string, string?> Settings = new()
    {
        ["Tollgate:Aliases:fast:0:Provider"] = "primary",
        ["Tollgate:TenantCache:TtlSeconds"] = "60",
        ["Tollgate:TenantCache:NegativeTtlSeconds"] = "10",
    };

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Deactivated_key_keeps_working_until_the_cache_ttl_expires()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        var key = await TestTenants.CreateAsync(connectionString, "demo", ["fast"], CancellationToken);
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var app = new TollgateAppFactory(connectionString, Settings, time);
        using var client = AuthenticationTests.ClientWithKey(app, key);
        await AssertStatusAsync(client, HttpStatusCode.OK);

        await SetActiveAsync(connectionString, "demo", false);
        time.Advance(TimeSpan.FromSeconds(59));
        await AssertStatusAsync(client, HttpStatusCode.OK);

        time.Advance(TimeSpan.FromSeconds(2));
        await AssertStatusAsync(client, HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Unknown_key_stays_rejected_until_the_negative_ttl_expires()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        var key = await TestTenants.CreateAsync(connectionString, "demo", ["fast"], CancellationToken, isActive: false);
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var app = new TollgateAppFactory(connectionString, Settings, time);
        using var client = AuthenticationTests.ClientWithKey(app, key);
        await AssertStatusAsync(client, HttpStatusCode.Unauthorized);

        await SetActiveAsync(connectionString, "demo", true);
        time.Advance(TimeSpan.FromSeconds(9));
        await AssertStatusAsync(client, HttpStatusCode.Unauthorized);

        time.Advance(TimeSpan.FromSeconds(2));
        await AssertStatusAsync(client, HttpStatusCode.OK);
    }

    [Fact]
    public async Task Unknown_keys_beyond_the_negative_cache_limit_are_looked_up_in_the_database()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        var first = await TestTenants.CreateAsync(connectionString, "first", ["fast"], CancellationToken, isActive: false);
        var second = await TestTenants.CreateAsync(connectionString, "second", ["fast"], CancellationToken, isActive: false);
        var settings = new Dictionary<string, string?>(Settings) { ["Tollgate:TenantCache:NegativeSizeLimit"] = "1" };
        await using var app = new TollgateAppFactory(connectionString, settings, new FakeTimeProvider(DateTimeOffset.UtcNow));
        using var firstClient = AuthenticationTests.ClientWithKey(app, first);
        using var secondClient = AuthenticationTests.ClientWithKey(app, second);
        await AssertStatusAsync(firstClient, HttpStatusCode.Unauthorized);  // fills the negative cache
        await AssertStatusAsync(secondClient, HttpStatusCode.Unauthorized); // doesn't fit: not cached

        await SetActiveAsync(connectionString, "second", true);

        // No time has passed, so only a key that was never cached can see the change.
        await AssertStatusAsync(secondClient, HttpStatusCode.OK);
    }

    [Fact]
    public async Task Cached_tenants_keep_working_while_the_database_is_down_and_misses_fail_closed()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        var cachedKey = await TestTenants.CreateAsync(connectionString, "cached", ["fast"], CancellationToken);
        var uncachedKey = await TestTenants.CreateAsync(connectionString, "uncached", ["fast"], CancellationToken);
        await using var app = new TollgateAppFactory(connectionString, Settings, new FakeTimeProvider(DateTimeOffset.UtcNow));
        using var cachedClient = AuthenticationTests.ClientWithKey(app, cachedKey);
        using var uncachedClient = AuthenticationTests.ClientWithKey(app, uncachedKey);
        await AssertStatusAsync(cachedClient, HttpStatusCode.OK);

        await TakeDatabaseDownAsync(connectionString);

        await AssertStatusAsync(cachedClient, HttpStatusCode.OK);
        await AssertStatusAsync(uncachedClient, HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task Slow_tenant_lookup_fails_closed_after_the_lookup_timeout()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        var key = await TestTenants.CreateAsync(connectionString, "demo", ["fast"], CancellationToken);
        var settings = new Dictionary<string, string?>(Settings) { ["Tollgate:TenantCache:LookupTimeoutSeconds"] = "0.5" };
        await using var app = new TollgateAppFactory(connectionString, settings);
        await using var lockHolder = new NpgsqlConnection(connectionString);
        await lockHolder.OpenAsync(CancellationToken);
        await using var transaction = await lockHolder.BeginTransactionAsync(CancellationToken);
        await using (var lockTable = new NpgsqlCommand("LOCK TABLE tenants IN ACCESS EXCLUSIVE MODE", lockHolder, transaction))
        {
            await lockTable.ExecuteNonQueryAsync(CancellationToken);
        }

        using var client = AuthenticationTests.ClientWithKey(app, key);
        var started = TimeProvider.System.GetTimestamp();
        using var response = await client.GetAsync("/v1/models", CancellationToken);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.ServiceUnavailable, "api_error", "service_unavailable");
        Assert.True(TimeProvider.System.GetElapsedTime(started) < TimeSpan.FromSeconds(5));
    }

    private static async Task AssertStatusAsync(HttpClient client, HttpStatusCode expected)
    {
        using var response = await client.GetAsync("/v1/models", CancellationToken);
        Assert.Equal(expected, response.StatusCode);
    }

    private static async Task SetActiveAsync(string connectionString, string name, bool isActive)
    {
        await using var db = PostgresFixture.CreateDbContext(connectionString);
        await db.Tenants.Where(t => t.Name == name)
            .ExecuteUpdateAsync(set => set.SetProperty(t => t.IsActive, isActive), CancellationToken);
    }

    /// <summary>Refuses new connections to the test database and ends the open ones (the gateway pools them).</summary>
    private static async Task TakeDatabaseDownAsync(string connectionString)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        var database = builder.Database!;
        builder.Database = "postgres";
        await using var connection = new NpgsqlConnection(builder.ConnectionString);
        await connection.OpenAsync(CancellationToken);
        // Identifiers can't be parameters; the name was generated by the fixture.
        await using var refuse = new NpgsqlCommand($"ALTER DATABASE \"{database}\" ALLOW_CONNECTIONS false", connection);
        await refuse.ExecuteNonQueryAsync(CancellationToken);
        await using var terminate = new NpgsqlCommand(
            "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = @database AND pid <> pg_backend_pid()",
            connection);
        terminate.Parameters.AddWithValue("database", database);
        await terminate.ExecuteNonQueryAsync(CancellationToken);
    }
}
