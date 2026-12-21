using Tollgate.Gateway.Auth;
using Tollgate.Gateway.Data;

namespace Tollgate.Tests.Infrastructure;

public static class TestTenants
{
    /// <summary>Inserts a tenant and returns its plaintext API key.</summary>
    public static async Task<string> CreateAsync(
        string connectionString,
        string name,
        string[] aliases,
        CancellationToken cancellationToken,
        bool isActive = true,
        long dailyTokenLimit = 1_000_000,
        int rpmLimit = 1_000)
    {
        var key = ApiKeys.Generate();
        await using var db = PostgresFixture.CreateDbContext(connectionString);
        db.Tenants.Add(new Tenant
        {
            Id = Guid.CreateVersion7(),
            Name = name,
            KeyHash = key.Hash,
            KeyPrefix = key.DisplayPrefix,
            DailyTokenLimit = dailyTokenLimit,
            RpmLimit = rpmLimit,
            AllowedAliases = [.. aliases],
            IsActive = isActive,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync(cancellationToken);
        return key.Key;
    }
}
