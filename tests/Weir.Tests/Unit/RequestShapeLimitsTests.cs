using System.Text;
using System.Text.Json;
using Weir.Gateway.Budget;
using Weir.Gateway.Endpoints;
using Weir.Gateway.Providers;
using Weir.Gateway.Routing;

namespace Weir.Tests.Unit;

/// <summary>
/// The JSON shape limits checked before a request body becomes a tree (SPEC §5.1), and the memory they bound (SPEC §12).
/// </summary>
public sealed class RequestShapeLimitsTests
{
    private const int MaxBodyBytes = 4 * 1024 * 1024;

    // Everything one request allocates while it is parsed, estimated and serialized for the upstream call: an upper
    // bound on what it holds, garbage included. Pinned in SPEC §12. Measured 2026-12-23, each shape in a fresh process
    // (cold ArrayPool, so pooled buffers count as allocations): 11–45 MiB, and 69 MiB for 4 MiB of emoji, which
    // System.Text.Json writes as \uXXXX surrogate pairs (12 bytes for 4) when it serializes the upstream body. In a
    // process whose pool is already warm the figure can only be lower.
    private const long MaxAllocatedBytes = 80L * 1024 * 1024;

    private static readonly GatewayOptions Defaults = new();
    private static readonly JsonShapeLimits DefaultLimits = new(Defaults.MaxRequestJsonValues, Defaults.MaxRequestJsonDepth);

    [Fact]
    public void A_body_with_more_json_values_than_the_limit_is_refused_before_parsing()
    {
        var limits = new JsonShapeLimits(MaxValues: 10, MaxDepth: 64);
        // {"model", "messages", the message object, role, content} = 5 values per body + 3 per message.
        var atLimit = Body(Messages(count: 2, content: "\"hi\""));        // 1 + 1 + 1 + 2×(1 + 1 + 1) = 9
        var overLimit = Body(Messages(count: 3, content: "\"hi\""));      // 12

        Assert.True(ChatRequest.TryParse(atLimit, limits, out _, out _));
        Assert.False(ChatRequest.TryParse(overLimit, limits, out _, out var error));
        Assert.Equal(400, error.StatusCode);
        Assert.Equal("invalid_request", error.Code.Value);
        Assert.Contains("more than 10 JSON values", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_full_body_of_tiny_values_is_refused_without_building_the_tree()
    {
        // The shape that retained ~196 MiB as a tree before the limit (SPEC §12): 2 million zeros in 4 MiB.
        var body = Body(Repeat("0", (MaxBodyBytes - 100) / 2));
        Assert.True(ChatRequest.TryParse(Body(Messages(1, "\"warm\"")), DefaultLimits, out _, out _));

        var before = GC.GetAllocatedBytesForCurrentThread();
        var parsed = ChatRequest.TryParse(body, DefaultLimits, out _, out var error);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.False(parsed);
        Assert.Contains("JSON values", error.Message, StringComparison.Ordinal);
        Assert.True(allocated < 64 * 1024, $"allocated {allocated} bytes");
    }

    [Fact]
    public void Property_names_and_closing_brackets_do_not_count_as_values()
    {
        // 1 root + model + messages array + message object + role + content = 6.
        var body = Body(Messages(count: 1, content: "\"hi\""));

        Assert.True(ChatRequest.TryParse(body, new JsonShapeLimits(MaxValues: 6, MaxDepth: 64), out _, out _));
        Assert.False(ChatRequest.TryParse(body, new JsonShapeLimits(MaxValues: 5, MaxDepth: 64), out _, out _));
    }

    [Fact]
    public void A_body_nested_deeper_than_the_limit_is_refused_and_one_at_the_limit_can_be_estimated_and_forwarded()
    {
        // Root object (1), messages array (2), message object (3), then nested arrays in "content".
        var depth = DefaultLimits.MaxDepth;
        var atLimit = Body(Messages(count: 1, content: Nested(depth - 3)));
        var overLimit = Body(Messages(count: 1, content: Nested(depth - 2)));

        Assert.True(ChatRequest.TryParse(atLimit, DefaultLimits, out var request, out _));
        CompletionLimits.ApplyCap(request.Body, 512);
        _ = new TokenEstimator(262_144, Defaults.PromptEstimate).Estimate(request.Body);
        Assert.NotEmpty(ProviderForwarder.Serialize(request.Body));
        Assert.False(ChatRequest.TryParse(overLimit, DefaultLimits, out _, out var error));
        Assert.Equal("invalid_request", error.Code.Value);
        Assert.Contains($"nested deeper than {depth} levels", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Defaults_admit_a_long_conversation_with_many_tools()
    {
        // A legitimate large request: 2,000 messages with tool calls and 128 tool definitions (~40,000 values).
        var messages = string.Join(",", Enumerable.Range(0, 2_000).Select(i => i % 2 == 0
            ? $$"""{"role":"user","content":"question {{i}}"}"""
            : $$$"""{"role":"assistant","content":null,"tool_calls":[{"id":"c{{{i}}}","type":"function","function":{"name":"lookup","arguments":"{\"q\":\"x\"}"}}]}"""));
        var tools = string.Join(",", Enumerable.Range(0, 128).Select(i =>
            $$$$"""{"type":"function","function":{"name":"tool{{{{i}}}}","description":"d","parameters":{"type":"object","properties":{"a":{"type":"string","enum":["x","y","z"]},"b":{"type":"integer"},"c":{"type":"array","items":{"type":"string"}}},"required":["a"]}}}"""));
        var body = Encoding.UTF8.GetBytes($$"""{"model":"fast","messages":[{{messages}}],"tools":[{{tools}}]}""");

        Assert.True(ChatRequest.TryParse(body, DefaultLimits, out _, out var error), error?.Message);
    }

    public static TheoryData<string> WorstCaseShapes() => new(
        "empty objects", "zeros", "empty strings", "small messages", "text parts at max bytes", "one huge text",
        "one huge text of html characters", "one huge text of emoji", "text parts with escapes", "unique text parts",
        "unique keys");

    [Theory]
    [MemberData(nameof(WorstCaseShapes))]
    public void Worst_case_request_allocates_a_bounded_amount_of_memory(string shape)
    {
        var body = WorstCaseBody(shape);
        Assert.True(body.Length <= MaxBodyBytes, $"{shape}: {body.Length} bytes");
        var estimator = new TokenEstimator(Defaults.EstimatorExactCountMaxChars, Defaults.PromptEstimate);
        // Warm the tokenizer and the JIT so that only the request's own allocations are measured.
        Assert.True(ChatRequest.TryParse(Body(Messages(1, "\"warm\"")), DefaultLimits, out var warm, out _));
        _ = MeteredFields.TryCheck(warm.Body, out _);
        CompletionLimits.ApplyCap(warm.Body, 512);
        _ = estimator.Estimate(warm.Body);
        _ = ProviderForwarder.Serialize(warm.Body);

        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.True(ChatRequest.TryParse(body, DefaultLimits, out var request, out var error), error?.Message);
        _ = MeteredFields.TryCheck(request.Body, out _);
        CompletionLimits.ApplyCap(request.Body, 512);
        _ = estimator.Estimate(request.Body);
        _ = ProviderForwarder.Serialize(request.Body);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        TestContext.Current.TestOutputHelper?.WriteLine($"{shape}: body {body.Length / 1048576.0:F2} MiB, allocated {allocated / 1048576.0:F1} MiB");
        // Without the value limit, 4 MiB of tiny values retained 120–280 MiB as a tree.
        Assert.True(allocated <= MaxAllocatedBytes, $"{shape}: allocated {allocated / 1048576.0:F1} MiB");
    }

    /// <summary>Bodies that maximize the tree for the default limits: as many values as allowed, within 4 MiB.</summary>
    private static byte[] WorstCaseBody(string shape)
    {
        var values = (int)Defaults.MaxRequestJsonValues - 10;
        return shape switch
        {
            "empty objects" => Body(Repeat("{}", values)),
            "zeros" => Body(Repeat("0", values)),
            "empty strings" => Body(Repeat("\"\"", values)),
            // 3 values per message.
            "small messages" => Body(Messages(values / 3, "\"hello\"")),
            // One message whose content holds as many text parts as fit (3 values each), each part's text filling
            // the 4 MiB evenly: both limits reached at once.
            "text parts at max bytes" => TextParts(values / 3),
            "one huge text" => Body(Messages(1, JsonSerializer.Serialize(new string('a', MaxBodyBytes - 100)))),
            // Characters the default JSON encoder escapes as \u003C when the body is serialized for the upstream call.
            "one huge text of html characters" => Body(Messages(1, $"\"{new string('<', MaxBodyBytes - 100)}\"")),
            "one huge text of emoji" => Body(Messages(1, $"\"{string.Concat(Enumerable.Repeat("😀", (MaxBodyBytes - 100) / 4))}\"")),
            // Every string has an escape, so the shape check has to decode each one.
            "text parts with escapes" => TextParts(values / 3, unit: "a\\n"),
            // Distinct text in every part, so the tokenizer's cache doesn't help.
            "unique text parts" => TextParts(values / 3, unique: true),
            // One object with as many distinct ~30-byte keys as fit: names become strings and dictionary entries.
            "unique keys" => Body(Messages(1, "{" + string.Join(",", Enumerable.Range(0, values - 10).Select(i => $"\"k{i:D28}\":0")) + "}")),
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };
    }

    private static byte[] TextParts(int parts, string unit = "a", bool unique = false)
    {
        const int Overhead = 30; // {"type":"text","text":""},
        var textLength = (MaxBodyBytes - 200) / parts - Overhead;
        var random = new Random(42);
        var content = string.Join(",", Enumerable.Range(0, parts).Select(_ =>
        {
            var text = unique
                ? new string(Enumerable.Range(0, textLength).Select(_ => (char)random.Next('a', 'z' + 1)).ToArray())
                : string.Concat(Enumerable.Repeat(unit, textLength / unit.Length));
            return $$"""{"type":"text","text":"{{text}}"}""";
        }));
        return Body($$"""{"role":"user","content":[{{content}}]}""");
    }

    private static string Repeat(string element, int count) => string.Join(",", Enumerable.Repeat(element, count));

    private static string Messages(int count, string content) =>
        string.Join(",", Enumerable.Repeat($$"""{"role":"user","content":{{content}}}""", count));

    private static string Nested(int arrays) => new string('[', arrays) + new string(']', arrays);

    private static byte[] Body(string messages) => Encoding.UTF8.GetBytes($$"""{"model":"fast","messages":[{{messages}}]}""");
}
