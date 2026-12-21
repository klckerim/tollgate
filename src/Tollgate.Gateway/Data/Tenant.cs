namespace Tollgate.Gateway.Data;

/// <summary>An application that calls the gateway with its own API key (SPEC §5.2).</summary>
public sealed class Tenant
{
    public Guid Id { get; set; }

    public required string Name { get; set; }

    /// <summary>SHA-256 of the full API key. The key itself is never stored.</summary>
    public required byte[] KeyHash { get; set; }

    /// <summary>The key's first 8 characters (<c>tg_</c> + 5), for display only.</summary>
    public required string KeyPrefix { get; set; }

    public long DailyTokenLimit { get; set; }

    public int RpmLimit { get; set; }

    public List<string> AllowedAliases { get; set; } = [];

    public bool IsActive { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; }
}
