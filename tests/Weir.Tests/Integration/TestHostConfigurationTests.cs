using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Weir.Gateway.Routing;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

public sealed class TestHostConfigurationTests
{
    [Fact]
    public async Task Test_host_ignores_the_shipped_appsettings()
    {
        await using var factory = new WeirAppFactory(WeirAppFactory.UnreachableDatabase, TestSettings.Gateway());

        var options = factory.Services.GetRequiredService<IOptions<GatewayOptions>>().Value;

        // The shipped file gives `writer` a second (secondary) target and prices real models.
        Assert.Equal(["primary-writer-model"], options.Aliases["writer"].Select(target => target.Model));
        Assert.Empty(options.Pricing);
    }
}
