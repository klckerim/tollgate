using System.Text;
using Weir.Gateway.Usage;

namespace Weir.Tests.Unit;

/// <summary>SPEC §5.4 step 3: what a provider's <c>usage</c> settles as.</summary>
public sealed class ProviderUsageTests
{
    [Fact]
    public void Prompt_plus_completion_when_total_is_absent()
    {
        Assert.Equal(new BilledTokens(10, 5), Read("""{"usage":{"prompt_tokens":10,"completion_tokens":5}}"""));
    }

    [Fact]
    public void Total_above_the_sum_counts_the_difference_as_output()
    {
        // Gemini reports thinking tokens only in total_tokens.
        var billed = Read("""{"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":40}}""");

        Assert.Equal(new BilledTokens(10, 30), billed);
        Assert.Equal(40, billed!.Value.Total);
    }

    [Fact]
    public void Total_below_the_sum_is_ignored()
    {
        Assert.Equal(new BilledTokens(10, 5), Read("""{"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":3}}"""));
    }

    [Fact]
    public void Other_usage_fields_are_ignored()
    {
        var billed = Read("""
            {"id":"x","choices":[],"usage":{"prompt_tokens":7,"completion_tokens":9,"total_tokens":16,
             "completion_tokens_details":{"reasoning_tokens":4},"queue_time":0.1}}
            """);

        Assert.Equal(new BilledTokens(7, 9), billed);
    }

    [Theory]
    [InlineData("""{"choices":[]}""")]
    [InlineData("""{"usage":null}""")]
    [InlineData("""{"usage":[1,2]}""")]
    [InlineData("""{"usage":{"completion_tokens":5}}""")]
    [InlineData("""{"usage":{"prompt_tokens":10}}""")]
    [InlineData("""{"usage":{"prompt_tokens":-1,"completion_tokens":5}}""")]
    [InlineData("""{"usage":{"prompt_tokens":1.5,"completion_tokens":5}}""")]
    [InlineData("""{"usage":{"prompt_tokens":1e2,"completion_tokens":5}}""")]
    [InlineData("""{"usage":{"prompt_tokens":"10","completion_tokens":5}}""")]
    [InlineData("""{"usage":{"prompt_tokens":10,"completion_tokens":null}}""")]
    [InlineData("""{"usage":{"prompt_tokens":99999999999999999999,"completion_tokens":5}}""")]
    [InlineData("""{"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":-1}}""")]
    [InlineData("""{"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":"40"}}""")]
    [InlineData("""{"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":null}}""")]
    [InlineData("""{"usage":{"prompt_tokens":1,"completion_tokens":1},"usage":{"prompt_tokens":1000,"completion_tokens":1}}""")]
    [InlineData("""{"usage":{"prompt_tokens":1,"prompt_tokens":1000,"completion_tokens":1}}""")]
    [InlineData("""{"choices":[{"a":1,"a":2}],"usage":{"prompt_tokens":10,"completion_tokens":5}}""")]
    public void Missing_or_invalid_usage_in_a_json_object_is_null(string body)
    {
        Assert.True(ProviderUsage.TryRead(Encoding.UTF8.GetBytes(body), out var usage, out _));
        Assert.Null(usage);
    }

    [Theory]
    [InlineData("""[{"usage":{"prompt_tokens":10,"completion_tokens":5}}]""")]
    [InlineData("\"ok\"")]
    [InlineData("42")]
    [InlineData("null")]
    [InlineData("not json")]
    [InlineData("""{"usage":{"prompt_tokens":10,"completion_tokens":5}""")]
    [InlineData("""{"choices":[]} trailing""")]
    [InlineData("<html>Bad gateway</html>")]
    [InlineData("   ")]
    [InlineData("")]
    public void Body_that_is_not_a_json_object_is_refused(string body)
    {
        Assert.False(ProviderUsage.TryRead(Encoding.UTF8.GetBytes(body), out var usage, out _));
        Assert.Null(usage);
    }

    [Fact]
    public void Leading_utf8_bom_is_allowed()
    {
        var body = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("""{"usage":{"prompt_tokens":10,"completion_tokens":5}}""")).ToArray();

        Assert.True(ProviderUsage.TryRead(body, out var usage, out _));
        Assert.Equal(new BilledTokens(10, 5), usage);
    }

    [Fact]
    public void Huge_counts_saturate_instead_of_overflowing()
    {
        var billed = Read($$$"""{"usage":{"prompt_tokens":{{{long.MaxValue}}},"completion_tokens":{{{long.MaxValue}}}}}""");

        Assert.Equal(new BilledTokens(long.MaxValue, 0), billed);
        Assert.Equal(long.MaxValue, billed!.Value.Total);
    }

    private static BilledTokens? Read(string body)
    {
        Assert.True(ProviderUsage.TryRead(Encoding.UTF8.GetBytes(body), out var usage, out _));
        return usage;
    }

    [Theory]
    [InlineData("\\ud800", null)]
    [InlineData("st\\u006fp", "stop")]
    public void Escaped_finish_reason_never_throws(string reason, string? expected)
    {
        // The provider has billed by now: an exception here would turn its answer into a 500.
        var body = $$$"""{"usage":{"prompt_tokens":10,"completion_tokens":5},"choices":[{"finish_reason":"{{{reason}}}"}]}""";

        Assert.True(ProviderUsage.TryRead(Encoding.UTF8.GetBytes(body), out var usage, out var finishReason));

        Assert.Equal(new BilledTokens(10, 5), usage);
        Assert.Equal(expected, finishReason);
    }

    [Theory]
    [InlineData("""{"\ud800":1,"usage":{"prompt_tokens":10,"completion_tokens":5},"choices":[{"finish_reason":"stop"}]}""")]
    [InlineData("""{"usage":{"prompt_tokens":10,"completion_tokens":5},"choices":[{"finish_reason":"stop","\udc00":1}]}""")]
    public void Property_name_that_is_not_text_leaves_the_usage_unknown(string body)
    {
        // Like a duplicate key: still an answer, but whether a key appears twice can't be told, so nothing in it is trusted.
        Assert.True(ProviderUsage.TryRead(Encoding.UTF8.GetBytes(body), out var usage, out var finishReason));

        Assert.Null(usage);
        Assert.Null(finishReason);
    }
}
