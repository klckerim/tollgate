using Microsoft.Extensions.Configuration;
using Weir.Gateway.RateLimiting;
using Weir.Gateway.Routing;

namespace Weir.Tests.Unit;

/// <summary>
/// The gateway's own appsettings.json. Integration tests don't load it (they bring their own route table), so a typo
/// in a shipped alias or price would otherwise only show up at deploy.
/// </summary>
public sealed class ShippedConfigurationTests
{
    private static readonly IConfigurationRoot Configuration = LoadConfiguration();
    private static readonly GatewayOptions Shipped = Configuration.GetSection(GatewayOptions.SectionName).Get<GatewayOptions>()
        ?? throw new InvalidOperationException("The Weir section is missing.");

    [Fact]
    public void Shipped_configuration_passes_startup_validation()
    {
        var result = new GatewayOptionsValidator().Validate(null, Shipped);

        Assert.True(result.Succeeded, result.FailureMessage);
    }

    [Fact]
    public void Shipped_configuration_leaves_admin_off()
    {
        // SPEC §14.1: in production /admin doesn't exist unless the operator sets the key.
        Assert.True(string.IsNullOrEmpty(Configuration["Weir:Admin:ApiKey"]));
        Assert.Empty(Configuration.GetSection("Weir:Admin:MockControl:Targets").GetChildren());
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

    [Fact]
    public void Shipped_configuration_keeps_forwarded_headers_off()
    {
        // Trusting a proxy belongs to the deployment's own settings (SPEC §5.3, §9), never to the shipped defaults.
        var settings = Configuration.GetSection(ForwardedHeadersSettings.SectionName).Get<ForwardedHeadersSettings>();

        Assert.NotNull(settings);
        Assert.False(settings.Enabled);
        Assert.Empty(settings.KnownNetworks);
        Assert.Equal(1, settings.ForwardLimit);
        Assert.True(new ForwardedHeadersSettingsValidator().Validate(null, settings).Succeeded);
        Assert.Equal(300, Configuration.GetSection(IpRateLimitOptions.SectionName).Get<IpRateLimitOptions>()?.PermitsPerMinute);
    }

    [Fact]
    public void Shipped_configuration_limits_concurrent_chat_completions_and_response_bodies()
    {
        // Together they bound what requests in flight can buffer (SPEC §12).
        Assert.Equal(32, Configuration.GetSection(ConcurrencyLimitOptions.SectionName).Get<ConcurrencyLimitOptions>()?.MaxRequests);
        Assert.Equal(4 * 1024 * 1024, Configuration.GetSection(GatewayOptions.SectionName).Get<GatewayOptions>()?.MaxResponseBodyBytes);
        Assert.Equal(4 * 1024 * 1024, new GatewayOptions().MaxResponseBodyBytes);
        Assert.Equal(32, new ConcurrencyLimitOptions().MaxRequests);
    }

    [Theory]
    [InlineData("Microsoft.AspNetCore")]
    [InlineData("Microsoft.EntityFrameworkCore")]
    [InlineData("System.Net.Http.HttpClient")]
    public void Shipped_configuration_exports_only_warnings_from_chatty_framework_categories(string category)
    {
        // Information from these logs every request, probe and SQL statement: no secret (LogExportAuditTests), but it
        // multiplies the exported log volume, and the free ingestion allowance is the cost limit (SPEC §5.7).
        Assert.Equal("Warning", Configuration[$"Logging:LogLevel:{category}"]);
    }

    [Fact]
    public void Development_local_fallback_goes_from_mock_to_mock_b_and_passes_startup_validation()
    {
        // SPEC §14.5: a fallback that never calls a real provider. Development only: production ships neither.
        var development = LoadConfiguration(development: true).GetSection(GatewayOptions.SectionName).Get<GatewayOptions>();

        Assert.NotNull(development);
        var result = new GatewayOptionsValidator().Validate(null, development);
        Assert.True(result.Succeeded, result.FailureMessage);
        Assert.Equal(
            [("mock", "mock-model"), ("mock-b", "mock-model")],
            development.Aliases["local-fallback"].Select(target => (target.Provider, target.Model)));
        Assert.True(new Uri(development.Providers["mock-b"].BaseUrl).IsLoopback);
        Assert.False(Shipped.Aliases.ContainsKey("local-fallback"));
        Assert.False(Shipped.Providers.ContainsKey("mock-b"));
    }

    private static IConfigurationRoot LoadConfiguration(bool development = false)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Weir.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var gateway = Path.Combine(directory.FullName, "src", "Weir.Gateway");
        var builder = new ConfigurationBuilder().AddJsonFile(Path.Combine(gateway, "appsettings.json"), optional: false);
        if (development)
        {
            builder.AddJsonFile(Path.Combine(gateway, "appsettings.Development.json"), optional: false);
        }

        return builder.Build();
    }
}
