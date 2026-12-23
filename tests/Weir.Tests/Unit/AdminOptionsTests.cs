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

    private const string Token = "control-token-0123456789";

    [Theory]
    [InlineData("a", "http://localhost:5090")]
    [InlineData("b", "http://127.0.0.1:5091/")]
    [InlineData("B", "https://mock.example.com")]
    public void Configured_chaos_target_passes_and_enables_chaos(string name, string baseUrl)
    {
        var options = WithTarget(name, new MockControlTarget { BaseUrl = baseUrl, Token = Token });

        var result = new AdminOptionsValidator().Validate(null, options);

        Assert.True(result.Succeeded, result.FailureMessage);
        Assert.True(options.MockControl.IsEnabled);
        Assert.Equal([name.ToLowerInvariant()], options.MockControl.Configured.Select(t => t.Name));
    }

    [Fact]
    public void Chaos_target_with_neither_url_nor_token_passes_and_leaves_chaos_off()
    {
        var options = WithTarget("b", new MockControlTarget { BaseUrl = "", Token = null });

        Assert.True(new AdminOptionsValidator().Validate(null, options).Succeeded);
        Assert.False(options.MockControl.IsEnabled);
    }

    [Theory]
    [InlineData("c", "http://localhost:5090", Token, "Targets:c")]
    [InlineData("a", "http://localhost:5090", null, "needs both BaseUrl and Token")]
    [InlineData("a", null, Token, "needs both BaseUrl and Token")]
    [InlineData("a", "localhost:5090", Token, "absolute http(s) URL")]
    [InlineData("a", "ftp://localhost:5090", Token, "absolute http(s) URL")]
    [InlineData("a", "http://user:pw@localhost:5090", Token, "user info")]
    [InlineData("a", "http://localhost:5090/?token=x", Token, "user info")]
    [InlineData("a", "http://mock.example.com", Token, "must use https")]
    [InlineData("a", "http://localhost:5090", "short-token", "Token must be at least 16")]
    [InlineData("a", "http://localhost:5090", " control-token-0123456789", "Token must be at least 16")]
    [InlineData("a", "http://localhost:5090", "control-token\r\n0123456789", "printable ASCII")]
    [InlineData("a", "http://localhost:5090", "control token 0123456789", "printable ASCII")]
    [InlineData("a", "http://localhost:5090", "control-token-ü0123456789", "printable ASCII")]
    public void Chaos_target_that_is_unknown_half_configured_or_unsafe_fails(
        string name, string? baseUrl, string? token, string expected)
    {
        var options = WithTarget(name, new MockControlTarget { BaseUrl = baseUrl, Token = token });

        var result = new AdminOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains(expected, result.FailureMessage, StringComparison.Ordinal);
        // The messages name the setting, never the value.
        Assert.DoesNotContain(Token, result.FailureMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(61)]
    public void Chaos_timeout_outside_1_to_60_seconds_fails(int seconds)
    {
        var options = new AdminOptions { ApiKey = Key, MockControl = { TimeoutSeconds = seconds } };

        var result = new AdminOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains("Weir:Admin:MockControl:TimeoutSeconds", result.FailureMessage, StringComparison.Ordinal);
    }

    private static AdminOptions WithTarget(string name, MockControlTarget target)
    {
        var options = new AdminOptions { ApiKey = Key };
        options.MockControl.Targets[name] = target;
        return options;
    }
}
