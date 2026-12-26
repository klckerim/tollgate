using System.Text.Json.Nodes;
using Weir.Gateway.Budget;
using Weir.Gateway.Routing;

namespace Weir.Tests.Unit;

/// <summary>
/// The prompt part of a reservation against what the providers really bill (ADR-0008, measured 2026-12-26). The Gemini
/// figures are its tokenizer's; 28 texts checked against live calls matched exactly. The Groq figures are its published
/// chat template around <c>o200k_base</c>. The margin is measured, not proven: these are the known answers.
/// </summary>
public sealed class PromptMarginTests
{
    private readonly TokenEstimator _estimator = new(int.MaxValue, new PromptEstimateOptions());

    [Theory]
    [InlineData("🎉👩\u200d💻🇹🇷👍🏽❤️\u200d🔥😀", 40, 791, 481)]
    [InlineData("人工智能正在改变我们的工作方式。许多公司开始使用大型语言模型来回答客户的问题。", 20, 491, 381)]
    [InlineData("تساعد البوابة الفرق الصغيرة على التحكم في تكلفة استخدام نماذج اللغة الكبيرة. ", 20, 413, 343)]
    [InlineData("q83vEjRWeJCrze8SNFZ4kKvN7xI0VniQ5fYHGCk6S1xtfo+QobLD1OX2BxgpOktcbX6PkKGyw9Tl9gcYKTpLXG1+j5Chsg==\n", 20, 1411, 1381)]
    [InlineData("7f3c1e9a-52b4-4d0e-9c6b-0a8d5f21e473\n", 40, 1391, 1481)]
    [InlineData("9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08\n", 25, 1171, 1501)]
    [InlineData("482.913,17.204,903.551,66.018,240.777\n", 40, 871, 1521)]
    // o200k_base packs these runs into a few long tokens; Gemini doesn't.
    [InlineData("-", 3000, 118, 189)]
    [InlineData("\r\n", 1500, 446, 3001)]
    [InlineData("\u00a0", 3000, 446, 6001)]
    [InlineData("\u3000", 3000, 259, 9001)]
    // Gemini starts a new token wherever one kind of whitespace changes to another. Blank lines that still hold their
    // indentation are the everyday case.
    [InlineData("\t\n", 1500, 446, 3001)]
    [InlineData(" \n", 1500, 821, 3001)]
    [InlineData("    \n", 600, 221, 1201)]
    public void One_message_reserves_at_least_what_groq_and_gemini_bill(string unit, int times, long groq, long gemini)
    {
        var reserved = Prompt(new JsonObject { ["role"] = "user", ["content"] = string.Concat(Enumerable.Repeat(unit, times)) });

        Assert.True(reserved >= Math.Max(groq, gemini), $"reserved {reserved}, Groq bills {groq}, Gemini {gemini}");
    }

    [Fact]
    public void The_chat_template_of_a_one_word_message_is_covered()
    {
        Assert.True(Prompt(new JsonObject { ["role"] = "user", ["content"] = "hi" }) >= 73);
    }

    [Theory]
    // Groq's template writes a tool's name twice: in the call and in the header of its result.
    [InlineData("f", 27)]
    [InlineData("get_current_weather_for_a_city_with_forecast_v2", 47)]
    [InlineData("x9x9x9x9x9x9x9x9x9x9x9x9x9x9x9x9x9x9x9x9x9x9x9x9x9x9x9x9x9x9x9x9", 153)]
    public void Tool_history_reserves_at_least_what_groq_bills(string name, long groqPerCall)
    {
        const int Calls = 20;
        List<JsonNode> messages = [new JsonObject { ["role"] = "user", ["content"] = "hi" }];
        for (var i = 0; i < Calls; i++)
        {
            messages.Add(new JsonObject
            {
                ["role"] = "assistant",
                ["tool_calls"] = new JsonArray(new JsonObject
                {
                    ["id"] = "1",
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = name, ["arguments"] = "{}" },
                }),
            });
            messages.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = "1", ["content"] = "ok" });
        }

        var reserved = Prompt([.. messages]);

        Assert.True(reserved >= 73 + Calls * groqPerCall, $"reserved {reserved}, Groq bills {73 + Calls * groqPerCall}");
    }

    [Theory]
    [InlineData("tool_calls", true)]
    [InlineData("function_call", true)]
    [InlineData("tool_calls", false)] // the result stands before the call
    public void Tool_result_costs_the_longest_tool_name_wherever_the_call_stands(string field, bool callFirst)
    {
        const string Name = "get_current_weather_for_a_city_with_forecast_v2"; // 11 tokens
        JsonNode called = new JsonObject { ["name"] = Name, ["arguments"] = "{}" };
        if (field == "tool_calls")
        {
            called = new JsonArray(new JsonObject { ["id"] = "1", ["type"] = "function", ["function"] = called });
        }

        var call = new JsonObject { ["role"] = "assistant", [field] = called };
        JsonNode[] results = [.. Enumerable.Range(0, 10).Select(_ => new JsonObject { ["role"] = "tool", ["content"] = "ok" })];

        var alone = Prompt(call.DeepClone());
        var together = callFirst ? Prompt([call, .. results]) : Prompt([.. results, call]);

        // 8 for the message, 1 for its text, 11 or more for the name.
        Assert.True(together - alone >= 10 * (8 + 1 + 11), $"10 results added {together - alone}");
    }

    [Theory]
    [InlineData("name")]
    [InlineData("reasoning")]
    [InlineData("reasoning_content")]
    [InlineData("refusal")]
    [InlineData("tool_call_id")]
    public void Text_in_any_message_field_is_counted(string field)
    {
        // Measured on Groq: a long `name` was billed 110 tokens for an estimate of 2, `reasoning` 246 for 6.
        const string Text = "A whole prompt could be hidden in a field that nobody counts, so every field counts. ";
        var plain = Prompt(new JsonObject { ["role"] = "assistant", ["content"] = "hi" });
        var hidden = Prompt(new JsonObject { ["role"] = "assistant", ["content"] = "hi", [field] = string.Concat(Enumerable.Repeat(Text, 10)) });

        Assert.True(hidden - plain >= 10 * 18, $"'{field}' added {hidden - plain} tokens");
    }

    [Fact]
    public void A_text_costs_the_factor_plus_what_other_tokenizers_split_more_finely_and_never_more_than_its_bytes()
    {
        // The shipped margin: 1.5 per o200k_base token, 100 per request, 8 per message.
        const long Overhead = 108;

        Assert.Equal(Overhead + 15, Text(string.Concat(Enumerable.Repeat(" hello", 10)))); // 10 tokens
        Assert.Equal(Overhead + 9, Text("123456789")); // 3 tokens + 9 digits = 14, but only 9 bytes
        Assert.Equal(Overhead + 11 + 2, Text("Your order number is 42 today")); // 7 tokens → 11, + 2 digits
        Assert.Equal(Overhead + 5 + 2, Text("hello\r\nworld")); // 3 tokens → 5, + 2 for the carriage return
        Assert.Equal(Overhead + 12 + 2, Text("one\n  two\n  three\n")); // 8 tokens → 12, + 2 changes of whitespace
        Assert.Equal(Overhead + 3 + 4, Text("hello " + new string('-', 64))); // 2 tokens → 3, + 63 repeats / 16
    }

    [Fact]
    public void Every_message_and_every_earlier_tool_call_adds_the_template_overhead()
    {
        var user = new JsonObject { ["role"] = "user", ["content"] = "" };

        Assert.Equal(100 + 8, Prompt(user.DeepClone()));
        Assert.Equal(100 + 3 * 8, Prompt(user.DeepClone(), user.DeepClone(), user.DeepClone()));
    }

    private long Text(string text) => Prompt(new JsonObject { ["role"] = "user", ["content"] = text });

    private long Prompt(params JsonNode[] messages) =>
        _estimator.Estimate(new JsonObject { ["messages"] = new JsonArray(messages), ["max_tokens"] = 1L }).PromptTokens;
}
