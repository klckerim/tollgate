using System.Collections.Frozen;
using Microsoft.Extensions.Options;
using Weir.Gateway.Routing;

namespace Weir.Gateway.Usage;

/// <summary>Cost per request from <c>Weir:Pricing</c>, at the price configured when the app started (SPEC §5.6).</summary>
public sealed class PriceList(IOptions<GatewayOptions> options)
{
    private const decimal TokensPerPrice = 1_000_000m;

    // Provider names are case-insensitive (Weir:Providers is), model ids are not; the validator uses the same key.
    private readonly FrozenDictionary<(string Provider, string Model), ModelPrice> _prices = options.Value.Pricing
        .ToFrozenDictionary(price => (price.Provider.ToUpperInvariant(), price.Model));

    /// <summary>Whether <c>Weir:Pricing</c> has a price for the target; without one, a call is counted in
    /// <c>weir.pricing.missing</c> (SPEC §6).</summary>
    public bool HasPrice(RouteTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return _prices.ContainsKey((target.Provider.ToUpperInvariant(), target.Model));
    }

    /// <summary>
    /// input × <c>InputPer1M</c> + output × <c>OutputPer1M</c>, divided by a million. Null when the target has no price,
    /// or the product doesn't fit a decimal (a provider can report any usage; that must not fail the request).
    /// </summary>
    public decimal? CostUsd(RouteTarget target, BilledTokens tokens)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!_prices.TryGetValue((target.Provider.ToUpperInvariant(), target.Model), out var price))
        {
            return null;
        }

        try
        {
            return ((tokens.Input * price.InputPer1M) + (tokens.Output * price.OutputPer1M)) / TokensPerPrice;
        }
        catch (OverflowException)
        {
            return null;
        }
    }
}
