using System.Collections.Frozen;
using Microsoft.Extensions.Options;

namespace Weir.Gateway.Routing;

/// <summary>A target of an alias: which provider to call and which model id to put in the request.</summary>
public sealed record RouteTarget(string Provider, string Model);

/// <summary>Resolves a client's <c>model</c> (an alias) to its targets in fallback order. Alias names are case-sensitive.</summary>
public sealed class AliasCatalog(IOptions<GatewayOptions> options)
{
    private readonly FrozenDictionary<string, IReadOnlyList<RouteTarget>> _aliases = options.Value.Aliases
        .ToFrozenDictionary(
            alias => alias.Key,
            alias => (IReadOnlyList<RouteTarget>)[.. alias.Value.Select(t => new RouteTarget(t.Provider, t.Model))],
            StringComparer.Ordinal);

    private readonly CompletionCapOptions _caps = options.Value.CompletionCaps;

    public IEnumerable<string> Names => _aliases.Keys;

    public bool TryGetTargets(string alias, out IReadOnlyList<RouteTarget> targets) =>
        _aliases.TryGetValue(alias, out targets!);

    /// <summary>The completion limit of a request to <paramref name="alias"/> that has none of its own (ADR-0008).</summary>
    public long CompletionCap(string alias) => _caps.Aliases.TryGetValue(alias, out var cap) ? cap : _caps.Default;
}
