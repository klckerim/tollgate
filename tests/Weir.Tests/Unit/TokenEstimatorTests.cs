using System.Text.Json.Nodes;
using Weir.Gateway.Budget;

namespace Weir.Tests.Unit;

public sealed class TokenEstimatorTests
{
    private const long DefaultReserve = 512;

    private readonly TokenEstimator _estimator = new(DefaultReserve);

    [Theory]
    // Known answers for o200k_base. The last two differ under cl100k_base (14 and 4), so they pin the encoding.
    [InlineData("hello world", 2)]
    [InlineData("Hello, world!", 4)]
    [InlineData("", 0)]
    [InlineData("Merhaba dünya, bugün nasılsınız?", 10)]
    [InlineData("こんにちは世界", 2)]
    public void Prompt_tokens_match_o200k_base(string text, long expected)
    {
        var estimate = _estimator.Estimate(Body($$"""{"messages":[{"role":"user","content":{{Json(text)}}}]}"""));

        Assert.Equal(expected, estimate.PromptTokens);
    }

    [Fact]
    public void Prompt_tokens_sum_the_text_of_every_message_and_text_part()
    {
        var estimate = _estimator.Estimate(Body("""
            {"messages":[
              {"role":"system","content":"hello world"},
              {"role":"user","content":[
                {"type":"text","text":"hello world"},
                {"type":"image_url","image_url":{"url":"https://example.test/cat.png"}},
                {"type":"text","text":"Hello, world!"}
              ]},
              {"role":"tool","tool_call_id":"1","content":"hello world"}
            ]}
            """));

        Assert.Equal(2 + 2 + 4 + 2, estimate.PromptTokens);
    }

    [Fact]
    public void Prompt_tokens_include_the_names_and_arguments_of_earlier_tool_calls()
    {
        var estimate = _estimator.Estimate(Body("""
            {"messages":[
              {"role":"assistant","content":null,"tool_calls":[
                {"id":"1","type":"function","function":{"name":"hello world","arguments":"Hello, world!"}},
                {"id":"2","type":"function","function":{"name":7,"arguments":null}},
                "not a call"
              ]}
            ]}
            """));

        Assert.Equal(2 + 4, estimate.PromptTokens);
    }

    [Theory]
    [InlineData("<|endoftext|>")]
    [InlineData("<|endofprompt|>")]
    public void Special_token_text_is_counted_as_the_text_a_provider_bills(string special)
    {
        var once = _estimator.Estimate(Body($$"""{"messages":[{"role":"user","content":{{Json(special)}}}]}""")).PromptTokens;
        var repeated = _estimator.Estimate(Body($$"""{"messages":[{"role":"user","content":{{Json(string.Concat(Enumerable.Repeat(special, 100)))}}}]}""")).PromptTokens;

        // As a special token it would be 1 and 100.
        Assert.True(once >= 5, $"counted {once}");
        Assert.True(repeated >= 500, $"counted {repeated}");
    }

    [Theory]
    [InlineData("""{"messages":"not an array"}""")]
    [InlineData("""{"messages":[42, "text", ["nested"], null, {"role":"user"}, {"content":7}]}""")]
    [InlineData("""{"messages":[{"content":[{"type":"text"}, {"type":"text","text":7}, {"text":"no type"}, "part", null]}]}""")]
    [InlineData("""{}""")]
    public void Malformed_messages_count_as_no_prompt_tokens_without_throwing(string json)
    {
        Assert.Equal(0, _estimator.Estimate(Body(json)).PromptTokens);
    }

    [Theory]
    [InlineData("""{"max_completion_tokens":100,"max_tokens":200}""", 100)]
    [InlineData("""{"max_tokens":200}""", 200)]
    [InlineData("""{}""", DefaultReserve)]
    public void Completion_budget_prefers_max_completion_tokens_then_max_tokens_then_the_default(string limits, long expected)
    {
        Assert.Equal(expected, _estimator.Estimate(WithLimits(limits)).CompletionTokens);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("100.5")]
    [InlineData("\"100\"")]
    [InlineData("null")]
    [InlineData("true")]
    [InlineData("1e30")]
    [InlineData("9223372036854775808")]
    public void Invalid_limit_falls_back_to_the_next_source(string value)
    {
        Assert.Equal(200, _estimator.Estimate(WithLimits($$"""{"max_completion_tokens":{{value}},"max_tokens":200}""")).CompletionTokens);
        Assert.Equal(DefaultReserve, _estimator.Estimate(WithLimits($$"""{"max_tokens":{{value}}}""")).CompletionTokens);
    }

    [Fact]
    public void Total_is_prompt_plus_completion()
    {
        var estimate = _estimator.Estimate(Body("""{"messages":[{"role":"user","content":"Hello, world!"}],"max_tokens":10}"""));

        Assert.Equal(14, estimate.Total);
    }

    [Fact]
    public void Total_saturates_instead_of_overflowing()
    {
        var estimate = _estimator.Estimate(Body($$"""{"messages":[{"role":"user","content":"hello world"}],"max_tokens":{{long.MaxValue}}}"""));

        Assert.Equal(long.MaxValue, estimate.CompletionTokens);
        Assert.Equal(long.MaxValue, estimate.Total);
    }

    [Fact]
    public void Concurrent_estimates_agree_with_a_sequential_one()
    {
        var body = Body($$"""{"messages":[{"role":"user","content":{{Json(string.Concat(Enumerable.Repeat("The quick brown fox jumps over the lazy dog. ", 200)))}}}]}""");
        var expected = new TokenEstimator(DefaultReserve).Estimate(body);

        var results = new TokenEstimate[64];
        Parallel.For(0, results.Length, i => results[i] = new TokenEstimator(DefaultReserve).Estimate(body));

        Assert.All(results, result => Assert.Equal(expected, result));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Default_reserve_must_be_positive(long reserve)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TokenEstimator(reserve));
    }

    private static JsonObject Body(string json) => JsonNode.Parse(json)!.AsObject();

    private static JsonObject WithLimits(string limits)
    {
        var body = Body(limits);
        body["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "hi" });
        return body;
    }

    private static string Json(string text) => JsonValue.Create(text).ToJsonString();
}
