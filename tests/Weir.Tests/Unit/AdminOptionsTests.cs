using Weir.Gateway.Admin;

namespace Weir.Tests.Unit;

public sealed class AdminOptionsTests
{
    private const string Key = "0123456789abcdef0123456789abcdef";

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Unset_key_passes_and_leaves_admin_off(string? key)
    {
        var options = new AdminOptions { ApiKey = key, DashboardUrl = "not a url" };

        Assert.False(options.IsEnabled);
        Assert.True(new AdminOptionsValidator().Validate(null, options).Succeeded);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("http://localhost:17000")]
    [InlineData("https://localhost:17000/")]
    public void Key_of_32_characters_with_an_absent_or_http_dashboard_url_passes(string? dashboardUrl)
    {
        var result = new AdminOptionsValidator().Validate(null, new AdminOptions { ApiKey = Key, DashboardUrl = dashboardUrl });

        Assert.True(result.Succeeded, result.FailureMessage);
    }

    [Theory]
    [InlineData("localhost:17000")]
    [InlineData("/traces")]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///etc/passwd")]
    [InlineData("https://user:secret@localhost:17000")]
    public void Dashboard_url_that_is_not_absolute_http_fails(string dashboardUrl)
    {
        var result = new AdminOptionsValidator().Validate(null, new AdminOptions { ApiKey = Key, DashboardUrl = dashboardUrl });

        Assert.True(result.Failed);
        Assert.Contains("Weir:Admin:DashboardUrl", result.FailureMessage, StringComparison.Ordinal);
    }
}
