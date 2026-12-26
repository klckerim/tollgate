using System.Text;
using System.Text.Json.Nodes;
using Microsoft.ML.Tokenizers;
using Weir.Gateway.Budget;
using Weir.Gateway.Routing;

namespace Weir.Tests.Unit;

public sealed class TokenEstimatorTests
{
    private const int Unlimited = int.MaxValue;

    /// <summary>No margin, so these tests see what is counted; PromptMarginTests covers the margin itself.</summary>
    private static readonly PromptEstimateOptions NoMargin = new() { TextFactor = 1, TokensPerRequest = 0, TokensPerMessage = 0 };

    private readonly TokenEstimator _estimator = new(Unlimited, NoMargin);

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
                {"type":"text","text":"Hello, world!"}
              ]},
              {"role":"tool","tool_call_id":"1","content":"hello world"}
            ]}
            """));

        // The tool_call_id is text a provider may bill, too: 1 token.
        Assert.Equal(2 + 2 + 4 + 1 + 2, estimate.PromptTokens);
    }

    [Fact]
    public void Prompt_tokens_include_the_names_and_arguments_of_earlier_tool_calls()
    {
        var estimate = _estimator.Estimate(Body("""
            {"messages":[
              {"role":"assistant","content":null,"tool_calls":[
                {"id":"1","type":"function","function":{"name":"hello world","arguments":"Hello, world!"}},
                {"id":"2","type":"function","function":{"name":7,"arguments":null}},
                {"id":"3","type":"function","function":{"name":"hello world","arguments":{"city":"Ankara"}}},
                "not a call"
              ]}
            ]}
            """));

        // A name or arguments that aren't a string count by their JSON size: 7 is 1 byte, the object 17. So does
        // something that isn't a call. Each id is 1 token.
        Assert.Equal(
            2 + 4 + 1 + 2 + """{"city":"Ankara"}""".Length + 3 + "\"not a call\"".Length, estimate.PromptTokens);
    }

    [Fact]
    public void Legacy_function_call_in_earlier_messages_adds_the_utf8_byte_length_of_its_compact_json()
    {
        // The deprecated single `function_call` on an assistant message (name + arguments) is sent back to the model as
        // prompt, like `tool_calls`; counted like the legacy `functions`, by size.
        const string FunctionCall = """{"name":"hava_durumu","arguments":"{\"city\":\"İstanbul\"}"}""";
        var body = Body($$"""
            {"messages":[
              {"role":"user","content":"hello world"},
              {"role":"assistant","content":null,"function_call": {{JsonNode.Parse(FunctionCall)!.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true })}}},
              {"role":"function","name":"hava_durumu","content":"hello world"},
              {"role":"assistant","content":null,"function_call":null}
            ]}
            """);

        var estimate = _estimator.Estimate(body);

        // The escaped quotes inside "arguments" stay escaped in the compact JSON: \" is 2 bytes, as the client sent it.
        // The function's name on its result message is 4 tokens.
        Assert.Equal(2 + 2 + 4 + Encoding.UTF8.GetByteCount(FunctionCall), estimate.PromptTokens);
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
    [InlineData("""{"messages":[42, "text", ["nested"], null, {"role":"user"}, {"content":null}]}""")]
    [InlineData("""{"messages":[{"content":[{"type":"text"}, {"type":"text","text":null}, null]}]}""")]
    [InlineData("""{"messages":[{"role":"user","content":"hello world"}],"tools":null,"response_format":null,"functions":null}""", 2)]
    [InlineData("""{}""")]
    public void Malformed_messages_count_as_no_prompt_tokens_without_throwing(string json, long expected = 0)
    {
        Assert.Equal(expected, _estimator.Estimate(Body(json)).PromptTokens);
    }

    // MeteredFields refuses these parts before the estimate; the estimator still never counts one as free.
    [Fact]
    public void Non_text_content_parts_add_the_utf8_byte_length_of_their_json()
    {
        string[] parts =
        [
            """{"type":"image_url","image_url":{"url":"https://example.test/cat.png","detail":"high"}}""",
            """{"type":"image_url","image_url":{"url":"data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="}}""",
            """{"type":"input_audio","input_audio":{"data":"UklGRiQAAABXQVZFZm10IBAAAAABAAEA","format":"wav"}}""",
            // Malformed parts aren't free either: a provider that accepts them may bill them.
            """{"text":"no type"}""",
            "\"part\"",
            "7",
        ];
        var body = Body($$"""
            {"messages":[{"role":"user","content":[
              {"type":"text","text":"hello world"},
              {{string.Join(",\n  ", parts)}}
            ]}]}
            """);

        var estimate = _estimator.Estimate(body);

        Assert.Equal(2 + parts.Sum(part => (long)Encoding.UTF8.GetByteCount(part)), estimate.PromptTokens);
    }

    [Theory]
    [InlineData("""{"messages":[{"role":"user","content":7}]}""", 1)]
    [InlineData("""{"messages":[{"role":"user","content":{"text":"hello world"}}]}""", 22)]
    [InlineData("""{"messages":[{"role":"user","content":[{"type":"text","text":{"value":"hello world"}}]}]}""", 23)]
    [InlineData("""{"messages":[{"role":"user","content":[{"type":"text","text":true}]}]}""", 4)]
    public void Malformed_text_counts_its_json_size_instead_of_nothing(string json, long expected)
    {
        Assert.Equal(expected, _estimator.Estimate(Body(json)).PromptTokens);
    }

    [Fact]
    public void Tools_and_response_format_add_the_utf8_byte_length_of_their_compact_json()
    {
        // Non-ASCII text counts as its raw UTF-8 bytes, not as \uXXXX escapes; the whitespace a client sent doesn't count.
        const string Tools = """[{"type":"function","function":{"name":"hava_durumu","description":"İstanbul'da bugün hava nasıl? 東京も","parameters":{"type":"object","properties":{"city":{"type":"string"}},"required":["city"]}}}]""";
        const string ResponseFormat = """{"type":"json_schema","json_schema":{"name":"answer","schema":{"type":"object"},"strict":true}}""";
        var body = Body($$"""
            {
              "messages": [{"role":"user","content":"hello world"}],
              "tools": {{JsonNode.Parse(Tools)!.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true })}},
              "response_format": {{JsonNode.Parse(ResponseFormat)!.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true })}}
            }
            """);

        var estimate = _estimator.Estimate(body);

        Assert.Equal(2 + Encoding.UTF8.GetByteCount(Tools) + Encoding.UTF8.GetByteCount(ResponseFormat), estimate.PromptTokens);
    }

    [Fact]
    public void Legacy_functions_add_the_utf8_byte_length_of_their_compact_json_like_tools()
    {
        // The deprecated `functions` field carries the same schemas as `tools`, and providers that still accept it bill
        // it as prompt: it must not be free.
        const string Functions = """[{"name":"hava_durumu","description":"İstanbul'da bugün hava nasıl?","parameters":{"type":"object","properties":{"city":{"type":"string"}}}}]""";
        var body = Body($$"""
            {
              "messages": [{"role":"user","content":"hello world"}],
              "functions": {{JsonNode.Parse(Functions)!.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true })}}
            }
            """);

        var estimate = _estimator.Estimate(body);

        Assert.Equal(2 + Encoding.UTF8.GetByteCount(Functions), estimate.PromptTokens);
    }

    [Fact]
    public void Tools_and_response_format_count_whatever_json_they_hold()
    {
        var estimate = _estimator.Estimate(Body("""{"messages":[],"tools":"weather","response_format":42}"""));

        Assert.Equal("\"weather\"".Length + "42".Length, estimate.PromptTokens);
    }

    [Fact]
    public void A_large_image_data_uri_is_counted_by_its_size_without_tokenizing_it()
    {
        var dataUri = "data:image/png;base64," + new string('A', 3 * 1024 * 1024);
        var body = new JsonObject
        {
            ["max_tokens"] = 1L,
            ["messages"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonArray(new JsonObject
                {
                    ["type"] = "image_url",
                    ["image_url"] = new JsonObject { ["url"] = dataUri },
                }),
            }),
        };

        var estimate = new TokenEstimator(maxExactChars: 262_144, NoMargin).Estimate(body);

        Assert.Equal("""{"type":"image_url","image_url":{"url":""}}""".Length + dataUri.Length, estimate.PromptTokens);
    }

    [Fact]
    public void Total_with_tools_saturates_instead_of_overflowing()
    {
        var estimate = _estimator.Estimate(Body($$"""{"messages":[],"tools":[{"type":"function"}],"max_tokens":{{long.MaxValue}}}"""));

        Assert.Equal("""[{"type":"function"}]""".Length, estimate.PromptTokens);
        Assert.Equal(long.MaxValue, estimate.Total);
    }

    [Theory]
    [InlineData("""{"max_completion_tokens":100,"max_tokens":200}""", 100)]
    [InlineData("""{"max_tokens":200}""", 200)]
    public void Completion_budget_prefers_max_completion_tokens_then_max_tokens(string limits, long expected)
    {
        Assert.Equal(expected, _estimator.Estimate(WithLimits(limits)).CompletionTokens);
    }

    [Theory]
    [InlineData("max_completion_tokens", "0")]
    [InlineData("max_completion_tokens", "100.5")]
    [InlineData("max_tokens", "-5")]
    [InlineData("max_tokens", "\"100\"")]
    [InlineData("max_tokens", "1e30")]
    [InlineData("max_tokens", "9223372036854775808")]
    [InlineData("n", "0")]
    [InlineData("n", "true")]
    public void Invalid_limit_or_n_is_refused_instead_of_ignored(string field, string value)
    {
        // The body goes upstream unchanged; ignoring a value a lenient provider honours would under-reserve.
        Assert.Throws<ArgumentException>(() => _estimator.Estimate(WithLimits($$"""{"{{field}}":{{value}}}""")));
    }

    [Theory]
    [InlineData("""{"max_completion_tokens":100,"n":3}""", 300)]
    [InlineData("""{"max_tokens":200,"n":2}""", 400)]
    [InlineData("""{"max_tokens":200,"n":1}""", 200)]
    [InlineData("""{"max_tokens":200,"n":null}""", 200)]
    public void Completion_budget_is_multiplied_by_n(string limits, long expected)
    {
        Assert.Equal(expected, _estimator.Estimate(WithLimits(limits)).CompletionTokens);
    }

    [Fact]
    public void Prompt_tokens_are_not_multiplied_by_n()
    {
        var estimate = _estimator.Estimate(Body("""{"messages":[{"role":"user","content":"Hello, world!"}],"n":5}"""));

        Assert.Equal(4, estimate.PromptTokens);
    }

    [Fact]
    public void Completion_budget_times_n_saturates_instead_of_overflowing()
    {
        var estimate = _estimator.Estimate(WithLimits($$"""{"max_tokens":{{long.MaxValue / 2 + 1}},"n":2}"""));

        Assert.Equal(long.MaxValue, estimate.CompletionTokens);
    }

    [Fact]
    public void Text_beyond_the_exact_count_limit_is_bounded_by_its_utf8_byte_count()
    {
        var estimator = new TokenEstimator(maxExactChars: 11, NoMargin);

        // "hello world" (11 chars, 2 tokens) uses up the allowance; the same text again costs its 11 bytes.
        Assert.Equal(2 + 11, estimator.Estimate(Messages("hello world", "hello world")).PromptTokens);
        // A text longer than what is left is bounded as a whole: 7 chars × 3 bytes.
        Assert.Equal(21, new TokenEstimator(maxExactChars: 3, NoMargin).Estimate(Messages("こんにちは世界")).PromptTokens);
        // The allowance is per request, not per estimator.
        Assert.Equal(2, estimator.Estimate(Messages("hello world")).PromptTokens);
    }

    [Fact]
    public void A_huge_prompt_beyond_the_limit_is_bounded_without_tokenizing_it()
    {
        var text = new string('a', 4 * 1024 * 1024);

        var estimate = new TokenEstimator(maxExactChars: 262_144, NoMargin).Estimate(Messages(text));

        Assert.Equal(text.Length, estimate.PromptTokens);
    }

    [Fact]
    public void Every_o200k_base_token_covers_at_least_one_byte()
    {
        // Byte-level BPE splits the UTF-8 bytes of the input into tokens. If no token is empty, a text of B bytes
        // can't become more than B tokens, so the byte count is an upper bound for the token count.
        // An empty token would decode to an empty string. Ids 0–199,997 are o200k_base's ordinary tokens.
        var tokenizer = TiktokenTokenizer.CreateForEncoding("o200k_base");

        for (var id = 0; id <= 199_997; id++)
        {
            Assert.False(string.IsNullOrEmpty(tokenizer.Decode([id])), $"token {id} is empty");
        }

        Assert.All(tokenizer.SpecialTokens!.Keys, special => Assert.NotEmpty(special));
    }

    [Fact]
    public void Utf8_byte_count_is_an_upper_bound_for_the_token_count()
    {
        var tokenizer = TiktokenTokenizer.CreateForEncoding("o200k_base");
        var random = new Random(20261221);
        string[] alphabet =
        [
            "a", "Z", "7", " ", "  ", "\n", "\t", ".", ",", "!", "{", "\"", "'", "<|", "|>", "<|endoftext|>",
            "ş", "ğ", "ı", "İ", "ü", "é", "ß", "ж", "Ω", "ع", "א", "क", "日", "本", "語", "こ", "ん", "한",
            "\u0301", "\u200d", "😀", "👩‍💻", "🇹🇷", "\uffff", "\U0001F9EC",
        ];

        for (var i = 0; i < 2_000; i++)
        {
            var text = new StringBuilder();
            for (var length = random.Next(1, 300); length > 0; length--)
            {
                text.Append(alphabet[random.Next(alphabet.Length)]);
            }

            AssertBounded(tokenizer, text.ToString());
        }

        // Inputs that produce the most tokens per byte: runs of one character, digits, whitespace, symbols, emoji.
        foreach (var run in new[] { "a", "1", " ", "\n", "!", "<|", "😀", "日", "\u0301" })
        {
            AssertBounded(tokenizer, string.Concat(Enumerable.Repeat(run, 20_000)));
        }
    }

    private static void AssertBounded(Tokenizer tokenizer, string text)
    {
        var tokens = tokenizer.CountTokens(text);
        var bytes = Encoding.UTF8.GetByteCount(text);
        Assert.True(tokens <= bytes, $"{tokens} tokens > {bytes} bytes for \"{text[..Math.Min(text.Length, 40)]}\"");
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
        var expected = new TokenEstimator(Unlimited, NoMargin).Estimate(body);

        var results = new TokenEstimate[64];
        Parallel.For(0, results.Length, i => results[i] = new TokenEstimator(Unlimited, NoMargin).Estimate(body));

        Assert.All(results, result => Assert.Equal(expected, result));
    }

    [Fact]
    public void A_request_without_a_completion_limit_has_no_estimate()
    {
        // Nothing bounds its answer, so any number would be a guess: the handler applies the alias's cap first.
        var body = new JsonObject { ["messages"] = new JsonArray(), ["max_tokens"] = null };

        Assert.Throws<ArgumentException>(() => _estimator.Estimate(body));
        Assert.True(CompletionLimits.ApplyCap(body, 700));
        Assert.Equal(700, _estimator.Estimate(body).CompletionTokens);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Exact_count_limit_must_be_positive(int chars)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TokenEstimator(chars, NoMargin));
    }

    /// <summary>The body with a completion limit of 1 unless it has its own; an estimate needs one.</summary>
    private static JsonObject Body(string json)
    {
        var body = JsonNode.Parse(json)!.AsObject();
        if (!body.ContainsKey("max_tokens") && !body.ContainsKey("max_completion_tokens"))
        {
            body["max_tokens"] = 1L;
        }

        return body;
    }

    private static JsonObject Messages(params string[] texts) => new()
    {
        ["max_tokens"] = 1L,
        ["messages"] = new JsonArray([.. texts.Select(text => new JsonObject { ["role"] = "user", ["content"] = text })]),
    };

    private static JsonObject WithLimits(string limits)
    {
        var body = Body(limits);
        body["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "hi" });
        return body;
    }

    private static string Json(string text) => JsonValue.Create(text).ToJsonString();
}
