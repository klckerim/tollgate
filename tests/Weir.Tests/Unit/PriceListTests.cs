using Microsoft.Extensions.Options;
using Weir.Gateway.Routing;
using Weir.Gateway.Usage;

namespace Weir.Tests.Unit;

/// <summary>SPEC §5.6: cost = input × InputPer1M + output × OutputPer1M, divided by a million.</summary>
public sealed class PriceListTests
{
    private static readonly PriceList Prices = new(Options.Create(new GatewayOptions
    {
        Pricing =
        [
            new ModelPrice { Provider = "groq", Model = "openai/gpt-oss-20b", InputPer1M = 0.075m, OutputPer1M = 0.30m },
            new ModelPrice { Provider = "gemini", Model = "gemini-helium", InputPer1M = 1m, OutputPer1M = 2m },
        ],
    }));

    [Fact]
    public void Cost_prices_input_and_output_separately()
    {
        var cost = Prices.CostUsd(new RouteTarget("groq", "openai/gpt-oss-20b"), new BilledTokens(1_000, 600));

        Assert.Equal(0.000255m, cost); // (1000 × 0.075 + 600 × 0.30) / 1e6
    }

    [Fact]
    public void Provider_name_is_case_insensitive()
    {
        Assert.Equal(0.000003m, Prices.CostUsd(new RouteTarget("Gemini", "gemini-helium"), new BilledTokens(1, 1)));
    }

    [Theory]
    [InlineData("groq", "OPENAI/GPT-OSS-20B")]
    [InlineData("groq", "gemini-helium")]
    [InlineData("other", "openai/gpt-oss-20b")]
    public void Unpriced_target_has_no_cost(string provider, string model)
    {
        Assert.Null(Prices.CostUsd(new RouteTarget(provider, model), new BilledTokens(1_000, 1_000)));
    }

    [Fact]
    public void Zero_tokens_cost_nothing()
    {
        Assert.Equal(0m, Prices.CostUsd(new RouteTarget("gemini", "gemini-helium"), new BilledTokens(0, 0)));
    }

    [Fact]
    public void Cost_that_does_not_fit_a_decimal_is_unknown_instead_of_failing()
    {
        var prices = new PriceList(Options.Create(new GatewayOptions
        {
            Pricing = [new ModelPrice { Provider = "p", Model = "m", InputPer1M = 1e20m, OutputPer1M = 1e20m }],
        }));

        Assert.Null(prices.CostUsd(new RouteTarget("p", "m"), new BilledTokens(long.MaxValue, long.MaxValue)));
    }
}
