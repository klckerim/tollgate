using Microsoft.EntityFrameworkCore;
using Npgsql;
using Weir.Gateway.Data;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

public sealed class SchemaTests(PostgresFixture postgres)
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("tenants", "id,name,key_hash,key_prefix,daily_token_limit,rpm_limit,allowed_aliases,is_active,created_at")]
    [InlineData("daily_usage", "tenant_id,day,used_tokens,reserved_tokens")]
    [InlineData(
        "request_log",
        "id,tenant_id,alias,provider,model,status_code,error_code,prompt_tokens,completion_tokens,estimated_tokens,"
        + "usage_estimated,cost_usd,latency_ms,attempts,fallback_used,created_at,trace_id,finish_reason")]
    public async Task Migrations_create_the_tables_and_columns_named_in_the_spec(string table, string expectedColumns)
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);

        var columns = await QueryColumnsAsync(connectionString, table);

        Assert.Equal(expectedColumns.Split(','), columns);
    }

    [Fact]
    public async Task Tenant_round_trips_with_aliases_and_key_hash()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        var tenant = NewTenant("demo", keyHashSeed: 1);
        tenant.AllowedAliases = ["fast", "smart"];

        await using (var db = PostgresFixture.CreateDbContext(connectionString))
        {
            db.Tenants.Add(tenant);
            await db.SaveChangesAsync(CancellationToken);
        }

        await using (var db = PostgresFixture.CreateDbContext(connectionString))
        {
            var loaded = await db.Tenants.SingleAsync(t => t.KeyHash == tenant.KeyHash, CancellationToken);

            Assert.Equal("demo", loaded.Name);
            Assert.Equal(["fast", "smart"], loaded.AllowedAliases);
            Assert.Equal(200_000, loaded.DailyTokenLimit);
            Assert.True(loaded.IsActive);
        }
    }

    [Fact]
    public async Task Tenant_key_hash_is_unique()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        await using var db = PostgresFixture.CreateDbContext(connectionString);
        db.Tenants.AddRange(NewTenant("a", keyHashSeed: 7), NewTenant("b", keyHashSeed: 7));

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(CancellationToken));

        AssertViolates(exception, PostgresErrorCodes.UniqueViolation, "ix_tenants_key_hash");
    }

    [Fact]
    public async Task Tenant_name_is_unique()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        await using var db = PostgresFixture.CreateDbContext(connectionString);
        db.Tenants.AddRange(NewTenant("same", keyHashSeed: 1), NewTenant("same", keyHashSeed: 2));

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(CancellationToken));

        AssertViolates(exception, PostgresErrorCodes.UniqueViolation, "ix_tenants_name");
    }

    [Fact]
    public async Task Tenant_key_hash_must_be_a_sha256_hash()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        await using var db = PostgresFixture.CreateDbContext(connectionString);
        var tenant = NewTenant("demo", keyHashSeed: 1);
        tenant.KeyHash = new byte[16];
        db.Tenants.Add(tenant);

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(CancellationToken));

        AssertViolates(exception, PostgresErrorCodes.CheckViolation, "ck_tenants_key_hash_is_sha256");
    }

    [Theory]
    [InlineData(-1, 0, "ck_daily_usage_used_tokens_non_negative")]
    [InlineData(0, -1, "ck_daily_usage_reserved_tokens_non_negative")]
    public async Task Daily_usage_counters_cannot_go_negative(long used, long reserved, string constraint)
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        await using var db = PostgresFixture.CreateDbContext(connectionString);
        var tenant = NewTenant("demo", keyHashSeed: 1);
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync(CancellationToken);
        db.DailyUsage.Add(new DailyUsage
        {
            TenantId = tenant.Id,
            Day = new DateOnly(2026, 12, 21),
            UsedTokens = used,
            ReservedTokens = reserved,
        });

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(CancellationToken));

        AssertViolates(exception, PostgresErrorCodes.CheckViolation, constraint);
    }

    private static Tenant NewTenant(string name, byte keyHashSeed) => new()
    {
        Name = name,
        KeyHash = Enumerable.Repeat(keyHashSeed, 32).ToArray(),
        KeyPrefix = "wr_abcde",
        DailyTokenLimit = 200_000,
        RpmLimit = 60,
        CreatedAt = new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero),
    };

    private static void AssertViolates(DbUpdateException exception, string sqlState, string constraint)
    {
        var postgresException = Assert.IsType<PostgresException>(exception.InnerException);
        Assert.Equal(sqlState, postgresException.SqlState);
        Assert.Equal(constraint, postgresException.ConstraintName);
    }

    private static async Task<List<string>> QueryColumnsAsync(string connectionString, string table)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT column_name FROM information_schema.columns
            WHERE table_schema = 'public' AND table_name = @table
            ORDER BY ordinal_position
            """,
            connection);
        command.Parameters.AddWithValue("table", table);

        var columns = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(CancellationToken);
        while (await reader.ReadAsync(CancellationToken))
        {
            columns.Add(reader.GetString(0));
        }

        return columns;
    }
}
