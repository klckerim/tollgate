namespace Tollgate.Gateway.Data;

/// <summary>
/// A tenant's token usage for one UTC day (SPEC §5.4). Written by explicit SQL in <c>Budget/</c>, not through EF.
/// </summary>
public sealed class DailyUsage
{
    public Guid TenantId { get; set; }

    public DateOnly Day { get; set; }

    public long UsedTokens { get; set; }

    public long ReservedTokens { get; set; }
}
