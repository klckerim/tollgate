using Microsoft.Extensions.Configuration;
using Weir.Gateway.Routing;

namespace Weir.Tests.Unit;

/// <summary>
/// The gateway's own appsettings.json. Integration tests don't load it (they bring their own route table), so a typo
/// in a shipped alias or price would otherwise only show up at deploy.
/// </summary>
public sealed class ShippedConfigurationTests
{
    private static readonly GatewayOptions Shipped = Load();

    [Fact]
    public void Shipped_configuration_passes_startup_validation()
    {
        var result = new GatewayOptionsValidator().Validate(null, Shipped);

        Assert.True(result.Succeeded, result.FailureMessage);
    }

    [Fact]
    public void Every_shipped_alias_target_has_a_price()
    {
        var unpriced = Shipped.Aliases.Values.SelectMany(targets => targets)
            .Where(target => !Shipped.Pricing.Any(price =>
                string.Equals(price.Provider, target.Provider, StringComparison.OrdinalIgnoreCase)
                && price.Model == target.Model))
            .Select(target => $"{target.Provider}/{target.Model}");

        Assert.Empty(unpriced);
    }

    [Fact]
    public void Shipped_aliases_fall_back_across_providers()
    {
        Assert.Equal(["fast", "writer"], Shipped.Aliases.Keys.Order());
        Assert.All(Shipped.Aliases.Values, targets =>
            Assert.Equal(["primary", "secondary"], targets.Select(target => target.Provider)));
    }

    [Fact]
    public void Shipped_configuration_contains_no_provider_keys()
    {
        Assert.All(Shipped.Providers.Values, provider => Assert.True(string.IsNullOrEmpty(provider.ApiKey)));
    }

    private static GatewayOptions Load()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Weir.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(directory.FullName, "src", "Weir.Gateway", "appsettings.json"), optional: false)
            .Build();

        return configuration.GetSection(GatewayOptions.SectionName).Get<GatewayOptions>()
            ?? throw new InvalidOperationException("The Weir section is missing.");
    }
}
