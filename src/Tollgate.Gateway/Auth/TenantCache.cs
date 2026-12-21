using System.Collections.Frozen;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;
using Microsoft.Extensions.Options;
using Tollgate.Gateway.Data;

namespace Tollgate.Gateway.Auth;

/// <summary>
/// Looks tenants up by key hash, with a cache for valid tenants and a separate, size-limited cache for unknown keys
/// (SPEC §5.2). Separate so a flood of bad keys can't evict valid tenants; size-limited so it can't exhaust memory.
/// Both caches are keyed by the key's hash, never the key.
/// </summary>
public sealed class TenantCache : IDisposable
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TenantCacheOptions _options;
    private readonly MemoryCache _valid;
    private readonly MemoryCache _unknown;

    public TenantCache(IServiceScopeFactory scopeFactory, IOptions<TenantCacheOptions> options, TimeProvider timeProvider)
    {
        _scopeFactory = scopeFactory;
        _options = options.Value;
        var clock = new TimeProviderClock(timeProvider);
        _valid = new MemoryCache(new MemoryCacheOptions { Clock = clock });
        _unknown = new MemoryCache(new MemoryCacheOptions { Clock = clock, SizeLimit = _options.NegativeSizeLimit });
    }

    /// <summary>
    /// The active tenant with this key hash, or null for an unknown or inactive key. Throws when the database
    /// can't be queried on a cache miss; see <see cref="DatabaseFailures.IsDatabaseFailure"/>.
    /// </summary>
    public async Task<AuthenticatedTenant?> FindAsync(byte[] keyHash, CancellationToken cancellationToken)
    {
        var cacheKey = Convert.ToHexString(keyHash);
        if (_valid.TryGetValue(cacheKey, out AuthenticatedTenant? cached))
        {
            return cached;
        }

        if (_unknown.TryGetValue(cacheKey, out _))
        {
            return null;
        }

        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TollgateDbContext>();
        var row = await db.Tenants
            .AsNoTracking()
            .Where(t => t.KeyHash == keyHash)
            .Select(t => new { t.Id, t.Name, t.DailyTokenLimit, t.RpmLimit, t.AllowedAliases, t.IsActive })
            .SingleOrDefaultAsync(cancellationToken);

        if (row is not { IsActive: true })
        {
            _unknown.Set(cacheKey, true, new MemoryCacheEntryOptions
            {
                Size = 1,
                AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(_options.NegativeTtlSeconds),
            });
            return null;
        }

        var tenant = new AuthenticatedTenant(
            row.Id, row.Name, row.DailyTokenLimit, row.RpmLimit, row.AllowedAliases.ToFrozenSet(StringComparer.Ordinal));
        _valid.Set(cacheKey, tenant, TimeSpan.FromSeconds(_options.TtlSeconds));
        return tenant;
    }

    public void Dispose()
    {
        _valid.Dispose();
        _unknown.Dispose();
    }

    /// <summary>Lets the caches' expiry follow <see cref="TimeProvider"/>, so tests can move time.</summary>
    private sealed class TimeProviderClock(TimeProvider timeProvider) : ISystemClock
    {
        public DateTimeOffset UtcNow => timeProvider.GetUtcNow();
    }
}
