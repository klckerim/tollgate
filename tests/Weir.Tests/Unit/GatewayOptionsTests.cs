using Weir.Gateway.Providers;
using Weir.Gateway.Routing;

namespace Weir.Tests.Unit;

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

        AssertFails(options, "Weir:Providers:primary:BaseUrl");
    }

    [Theory]
    [InlineData("https://user:secret@provider.example/v1")]
    [InlineData("https://provider.example/v1?key=secret")]
    [InlineData("https://provider.example/v1#secret")]
    public void Provider_base_url_carries_no_credential(string baseUrl)
    {
        var options = ValidOptions();
        options.Providers["primary"].BaseUrl = baseUrl;

        AssertFails(options, "Weir:Providers:primary:BaseUrl");
    }

    [Theory]
    [InlineData("http://provider.example/v1", "key", false)]
    [InlineData("http://localhost:8080/v1", "key", true)]
    [InlineData("http://127.0.0.1:8080/v1", "key", true)]
    [InlineData("http://mockprovider/v1", null, true)]
    [InlineData("https://provider.example/v1", "key", true)]
    public void Provider_key_is_only_sent_over_https_or_to_loopback(string baseUrl, string? apiKey, bool valid)
    {
        var options = ValidOptions();
        options.Providers["primary"] = new ProviderOptions { BaseUrl = baseUrl, ApiKey = apiKey };

        var result = new GatewayOptionsValidator().Validate(null, options);

        Assert.Equal(valid, result.Succeeded);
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

        AssertFails(options, "Weir:Aliases:fast:0:Model");
    }

    [Fact]
    public void Alias_needs_at_least_one_target()
    {
        var options = ValidOptions();
        options.Aliases["empty"] = [];

        AssertFails(options, "Weir:Aliases:empty needs at least one target");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(30_000_001)]
    public void Max_request_body_must_be_within_kestrels_limit(long bytes)
    {
        var options = ValidOptions();
        options.MaxRequestBodyBytes = bytes;

        AssertFails(options, "MaxRequestBodyBytes");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Max_request_json_values_must_be_positive(long values)
    {
        var options = ValidOptions();
        options.MaxRequestJsonValues = values;

        AssertFails(options, "MaxRequestJsonValues");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65)]
    public void Max_request_json_depth_must_be_serializable(int depth)
    {
        var options = ValidOptions();
        options.MaxRequestJsonDepth = depth;

        AssertFails(options, "MaxRequestJsonDepth");
    }

    [Theory]
    [InlineData(0.99)]
    [InlineData(101)]
    [InlineData(double.NaN)]
    public void Prompt_text_factor_must_not_shrink_the_count(double factor)
    {
        var options = ValidOptions();
        options.PromptEstimate.TextFactor = factor;

        AssertFails(options, "PromptEstimate:TextFactor");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(100_001)]
    public void Prompt_overheads_must_be_a_plausible_number_of_tokens(long tokens)
    {
        var options = ValidOptions();
        options.PromptEstimate.TokensPerRequest = tokens;
        AssertFails(options, "PromptEstimate:TokensPerRequest");

        options = ValidOptions();
        options.PromptEstimate.TokensPerMessage = tokens;
        AssertFails(options, "PromptEstimate:TokensPerMessage");
    }

    [Fact]
    public void Max_response_body_must_be_positive()
    {
        var options = ValidOptions();
        options.MaxResponseBodyBytes = 0;

        AssertFails(options, "MaxResponseBodyBytes");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Completion_caps_must_be_positive(long tokens)
    {
        var options = ValidOptions();
        options.CompletionCaps.Default = tokens;
        AssertFails(options, "CompletionCaps:Default");

        options = ValidOptions();
        options.CompletionCaps.Aliases["fast"] = tokens;
        AssertFails(options, "CompletionCaps:Aliases:fast");
    }

    [Theory]
    [InlineData("fats")]
    [InlineData("Fast")] // alias names are case-sensitive
    public void Completion_cap_must_name_a_configured_alias(string alias)
    {
        var options = ValidOptions();
        options.CompletionCaps.Aliases[alias] = 100;

        AssertFails(options, $"CompletionCaps:Aliases:{alias} is not configured");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Estimator_exact_count_limit_must_be_positive(int chars)
    {
        var options = ValidOptions();
        options.EstimatorExactCountMaxChars = chars;

        AssertFails(options, "EstimatorExactCountMaxChars");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(3601)]
    [InlineData(double.NaN)]
    public void Timeouts_must_be_positive_and_at_most_an_hour(double seconds)
    {
        var attempt = ValidOptions();
        attempt.Timeouts.AttemptSeconds = seconds;
        var overall = ValidOptions();
        overall.Timeouts.OverallSeconds = seconds;
        var connect = ValidOptions();
        connect.Timeouts.ConnectSeconds = seconds;
        var bodyRead = ValidOptions();
        bodyRead.Timeouts.BodyReadSeconds = seconds;

        AssertFails(attempt, "Weir:Timeouts:AttemptSeconds");
        AssertFails(overall, "Weir:Timeouts:OverallSeconds");
        AssertFails(connect, "Weir:Timeouts:ConnectSeconds");
        AssertFails(bodyRead, "Weir:Timeouts:BodyReadSeconds");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    public void Minimum_request_body_rate_must_be_positive(double bytesPerSecond)
    {
        var options = ValidOptions();
        options.Timeouts.MinRequestBodyBytesPerSecond = bytesPerSecond;

        AssertFails(options, "Weir:Timeouts:MinRequestBodyBytesPerSecond");
    }

    [Theory]
    [InlineData("FailureRatio", 0)]
    [InlineData("FailureRatio", 1.01)]
    [InlineData("SamplingSeconds", 0.4)]
    [InlineData("SamplingSeconds", 86_401)]
    [InlineData("MinimumThroughput", 1)]
    [InlineData("BreakSeconds", 0.4)]
    [InlineData("BreakSeconds", double.NaN)]
    public void Circuit_breaker_settings_must_be_within_pollys_limits(string setting, double value)
    {
        var options = ValidOptions();
        var breaker = options.CircuitBreaker;
        switch (setting)
        {
            case "FailureRatio": breaker.FailureRatio = value; break;
            case "SamplingSeconds": breaker.SamplingSeconds = value; break;
            case "MinimumThroughput": breaker.MinimumThroughput = (int)value; break;
            default: breaker.BreakSeconds = value; break;
        }

        AssertFails(options, $"Weir:CircuitBreaker:{setting}");
    }

    [Fact]
    public void Circuit_breaker_defaults_to_the_spec_values()
    {
        var breaker = new GatewayOptions().CircuitBreaker;

        Assert.Equal((0.5, 30.0, 5, 30.0), (breaker.FailureRatio, breaker.SamplingSeconds, breaker.MinimumThroughput, breaker.BreakSeconds));
    }

    [Theory]
    [InlineData(30, 30)]
    [InlineData(30, 20)]
    public void Overall_deadline_must_be_longer_than_one_attempt(double attempt, double overall)
    {
        var options = ValidOptions();
        options.Timeouts.AttemptSeconds = attempt;
        options.Timeouts.OverallSeconds = overall;

        AssertFails(options, "Weir:Timeouts:OverallSeconds must be greater than Weir:Timeouts:AttemptSeconds");
    }

    [Fact]
    public void Timeouts_default_to_the_spec_values()
    {
        var timeouts = new GatewayOptions().Timeouts;

        Assert.Equal(TimeSpan.FromSeconds(30), timeouts.Attempt);
        Assert.Equal(TimeSpan.FromSeconds(60), timeouts.Overall);
        Assert.Equal(TimeSpan.FromSeconds(5), timeouts.Connect);
    }

    [Fact]
    public void Price_must_name_a_configured_provider()
    {
        var options = ValidOptions();
        options.Pricing.Add(new ModelPrice { Provider = "nope", Model = "p-model" });

        AssertFails(options, "Weir:Pricing:1:Provider 'nope'");
    }

    [Fact]
    public void Price_needs_a_model()
    {
        var options = ValidOptions();
        options.Pricing[0].Model = " ";

        AssertFails(options, "Weir:Pricing:0:Model");
    }

    [Theory]
    [InlineData(-0.01, 1)]
    [InlineData(1, -0.01)]
    public void Prices_must_not_be_negative(double input, double output)
    {
        var options = ValidOptions();
        options.Pricing[0].InputPer1M = (decimal)input;
        options.Pricing[0].OutputPer1M = (decimal)output;

        AssertFails(options, "must not be negative");
    }

    [Fact]
    public void A_model_is_priced_only_once()
    {
        var options = ValidOptions();
        options.Pricing.Add(new ModelPrice { Provider = "PRIMARY", Model = "p-model", InputPer1M = 9 });

        AssertFails(options, "a second time");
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
        Pricing = { new ModelPrice { Provider = "primary", Model = "p-model", InputPer1M = 0.17m, OutputPer1M = 0.36m } },
    };

    private static void AssertFails(GatewayOptions options, string expectedMessagePart)
    {
        var result = new GatewayOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains(expectedMessagePart, result.FailureMessage, StringComparison.Ordinal);
    }
}
