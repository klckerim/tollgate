using Tollgate.Gateway.Providers;
using Tollgate.Gateway.Routing;

namespace Tollgate.Tests.Unit;

public sealed class GatewayOptionsTests
{
    [Theory]
    [InlineData("https://api.groq.com/openai/v1", "https://api.groq.com/openai/v1/chat/completions")]
    [InlineData("https://api.groq.com/openai/v1/", "https://api.groq.com/openai/v1/chat/completions")]
    [InlineData(
        "https://generativelanguage.googleapis.com/v1beta/openai/",
        "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions")]
    [InlineData("http://mockprovider/v1", "http://mockprovider/v1/chat/completions")]
    public void Base_url_is_normalized_so_chat_completions_resolves_below_it(string baseUrl, string expected)
    {
        var resolved = new Uri(ProviderOptions.NormalizeBaseUrl(baseUrl), "chat/completions");

        Assert.Equal(expected, resolved.AbsoluteUri);
    }

    [Fact]
    public void Valid_options_pass()
    {
        var result = new GatewayOptionsValidator().Validate(null, ValidOptions());

        Assert.True(result.Succeeded, result.FailureMessage);
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("/v1")]
    [InlineData("ftp://example.com/v1")]
    public void Provider_base_url_must_be_an_absolute_http_url(string baseUrl)
    {
        var options = ValidOptions();
        options.Providers["primary"].BaseUrl = baseUrl;

        AssertFails(options, "Tollgate:Providers:primary:BaseUrl");
    }

    [Fact]
    public void Alias_target_must_name_a_configured_provider()
    {
        var options = ValidOptions();
        options.Aliases["fast"].Add(new AliasTarget { Provider = "typo", Model = "m" });

        AssertFails(options, "'typo' is not configured");
    }

    [Fact]
    public void Alias_target_needs_a_model()
    {
        var options = ValidOptions();
        options.Aliases["fast"][0].Model = " ";

        AssertFails(options, "Tollgate:Aliases:fast:0:Model");
    }

    [Fact]
    public void Alias_needs_at_least_one_target()
    {
        var options = ValidOptions();
        options.Aliases["empty"] = [];

        AssertFails(options, "Tollgate:Aliases:empty needs at least one target");
    }

    [Fact]
    public void Max_request_body_must_be_positive()
    {
        var options = ValidOptions();
        options.MaxRequestBodyBytes = 0;

        AssertFails(options, "MaxRequestBodyBytes");
    }

    [Fact]
    public void Alias_catalog_keeps_targets_in_fallback_order_and_is_case_sensitive()
    {
        var catalog = new AliasCatalog(Microsoft.Extensions.Options.Options.Create(ValidOptions()));

        Assert.True(catalog.TryGetTargets("fast", out var targets));
        Assert.Equal([new RouteTarget("primary", "p-model"), new RouteTarget("secondary", "s-model")], targets);
        Assert.False(catalog.TryGetTargets("FAST", out _));
    }

    private static GatewayOptions ValidOptions() => new()
    {
        Providers =
        {
            ["primary"] = new ProviderOptions { BaseUrl = "https://primary.example/v1" },
            ["secondary"] = new ProviderOptions { BaseUrl = "https://secondary.example/openai/" },
        },
        Aliases =
        {
            ["fast"] =
            [
                new AliasTarget { Provider = "primary", Model = "p-model" },
                new AliasTarget { Provider = "secondary", Model = "s-model" },
            ],
        },
    };

    private static void AssertFails(GatewayOptions options, string expectedMessagePart)
    {
        var result = new GatewayOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains(expectedMessagePart, result.FailureMessage, StringComparison.Ordinal);
    }
}
