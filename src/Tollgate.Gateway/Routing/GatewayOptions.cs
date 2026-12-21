using Tollgate.Gateway.Providers;

namespace Tollgate.Gateway.Routing;

/// <summary>The <c>Tollgate</c> configuration section (SPEC §5.5).</summary>
public sealed class GatewayOptions
{
    public const string SectionName = "Tollgate";

    public Dictionary<string, ProviderOptions> Providers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Alias → targets in fallback order.</summary>
    public Dictionary<string, List<AliasTarget>> Aliases { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Larger request bodies get a 413 (SPEC §5.1). At most Kestrel's own limit (30,000,000 bytes).</summary>
    public long MaxRequestBodyBytes { get; set; } = 4 * 1024 * 1024;

    /// <summary>
    /// Larger (decompressed) provider responses fail the attempt, so a misbehaving provider can't exhaust memory.
    /// </summary>
    public long MaxResponseBodyBytes { get; set; } = 16 * 1024 * 1024;
}

public sealed class AliasTarget
{
    public string Provider { get; set; } = string.Empty;

    public string Model { get; set; } = string.Empty;
}
