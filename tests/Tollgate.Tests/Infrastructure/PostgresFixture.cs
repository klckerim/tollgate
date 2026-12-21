using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;
using Tollgate.Gateway.Data;

[assembly: AssemblyFixture(typeof(Tollgate.Tests.Infrastructure.PostgresFixture))]

namespace Tollgate.Tests.Infrastructure;

/// <summary>
/// One PostgreSQL container for the whole test run. Each test gets its own database, so tests stay isolated
/// and can run in parallel.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer container = new PostgreSqlBuilder("postgres:17-alpine").Build();

    public async ValueTask InitializeAsync() => await container.StartAsync();

    public ValueTask DisposeAsync() => container.DisposeAsync();

    /// <summary>Creates an empty database and returns its connection string.</summary>
    public async Task<string> CreateEmptyDatabaseAsync(CancellationToken cancellationToken)
    {
        var name = $"test_{Guid.NewGuid():N}";

        await using (var connection = new NpgsqlConnection(container.GetConnectionString()))
        {
            await connection.OpenAsync(cancellationToken);
            // Identifiers can't be parameters; the name is generated above, never external input.
            await using var command = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", connection);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        // No pooling: every test has its own database, so pools would never be shared and idle connections
        // would pile up towards PostgreSQL's max_connections as the suite grows.
        return new NpgsqlConnectionStringBuilder(container.GetConnectionString()) { Database = name, Pooling = false }
            .ConnectionString;
    }

    /// <summary>Creates a database with all migrations applied and returns its connection string.</summary>
    public async Task<string> CreateMigratedDatabaseAsync(CancellationToken cancellationToken)
    {
        var connectionString = await CreateEmptyDatabaseAsync(cancellationToken);
        await using var db = CreateDbContext(connectionString);
        await db.Database.MigrateAsync(cancellationToken);
        return connectionString;
    }

    public static TollgateDbContext CreateDbContext(string connectionString) =>
        new(new DbContextOptionsBuilder<TollgateDbContext>().UseNpgsql(connectionString).Options);
}
