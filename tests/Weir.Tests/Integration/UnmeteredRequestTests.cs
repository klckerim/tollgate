using System.Net;
using System.Text.Json.Nodes;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>
/// Weir's general rule (ADR-0008, SPEC §5.1): nothing whose token cost it can't estimate goes upstream. Each case here
/// reached the provider before the rule existed.
/// </summary>
public sealed class UnmeteredRequestTests(PostgresFixture postgres)
{
    private const string CompletionBody = """{"id":"chatcmpl-1","choices":[],"usage":{"prompt_tokens":3,"completion_tokens":5}}""";

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Theory]
    // Measured on Gemini (2026-12-26): a 225-byte request with this kind of URL was billed 1,085 prompt tokens.
    [InlineData("""{"type":"image_url","image_url":{"url":"https://example.test/cat.png"}}""", "messages[0].content[1]")]
    [InlineData("""{"type":"image_url","image_url":{"url":"data:image/png;base64,iVBORw0KGgo="}}""", "messages[0].content[1]")]
    // 32 tokens per second of audio, whatever its size in bytes.
    [InlineData("""{"type":"input_audio","input_audio":{"data":"UklGRiQAAABXQVZF","format":"mp3"}}""", "messages[0].content[1]")]
    [InlineData("""{"type":"file","file":{"file_id":"file-abc123"}}""", "messages[0].content[1]")]
    [InlineData("""{"type":"file","file":{"filename":"a.pdf","file_data":"data:application/pdf;base64,JVBERi0="}}""", "messages[0].content[1]")]
    [InlineData("""{"type":"video_url","video_url":{"url":"https://example.test/clip.mp4"}}""", "messages[0].content[1]")]
    [InlineData("""{"type":"document","document":{"id":"doc-1"}}""", "messages[0].content[1]")]
    [InlineData("""{"image_url":{"url":"https://example.test/cat.png"}}""", "messages[0].content[1]")]
    [InlineData("\"a bare string\"", "messages[0].content[1]")]
    // Google's JSON parsers read camelCase names too, so a text part must hold nothing but text.
    [InlineData("""{"type":"text","text":"hi","imageUrl":{"url":"https://example.test/cat.png"}}""", "messages[0].content[1].imageUrl")]
    [InlineData("""{"type":"text","text":{"file_uri":"https://example.test/a.txt"}}""", "messages[0].content[1].text")]
    public Task Content_part_that_is_not_text_is_refused(string part, string named) =>
        AssertRefusedAsync($$$"""{"model":"fast","messages":[{"role":"user","content":[{"type":"text","text":"hi"},{{{part}}}]}]}""", named);

    [Theory]
    // Gemini: a cache can hold up to a whole context window; the request only holds its name.
    [InlineData("extra_body", """{"google":{"cached_content":"cachedContents/abc"}}""")]
    [InlineData("extra_body", """{"google":{"thinking_config":{"thinking_level":"high"}}}""")]
    [InlineData("cached_content", "\"cachedContents/abc\"")]
    [InlineData("cachedContent", "\"cachedContents/abc\"")]
    // Groq: server-side search and documents.
    [InlineData("search_settings", """{"include_domains":["example.test"]}""")]
    [InlineData("include_domains", """["example.test"]""")]
    [InlineData("exclude_domains", """["example.test"]""")]
    [InlineData("compound_custom", """{"tools":{"enabled_tools":["web_search"]}}""")]
    [InlineData("documents", """[{"source":{"type":"text","text":"a long document"}}]""")]
    [InlineData("citation_options", "\"enabled\"")]
    // OpenAI: search, audio output, and predictions billed on top of the completion.
    [InlineData("web_search_options", """{"search_context_size":"high"}""")]
    [InlineData("web_search_options", "{}")] // an empty object still switches it on
    [InlineData("modalities", """["text","audio"]""")]
    [InlineData("audio", """{"voice":"alloy","format":"wav"}""")]
    [InlineData("prediction", """{"type":"content","content":"a long prediction"}""")]
    // Whatever a provider adds next.
    [InlineData("vendor_extension", """{"nested":[1,2,3]}""")]
    [InlineData("Tools", """[{"type":"browser_search"}]""")]
    public Task Unknown_top_level_field_is_refused(string field, string value) =>
        AssertRefusedAsync($$"""{"model":"fast","messages":[{"role":"user","content":"hi"}],"{{field}}":{{value}}}""", $"'{field}'");

    [Theory]
    // Groq bills the search results as prompt: 4,468 tokens for a 41-token estimate (ADR-0008).
    [InlineData("""{"type":"browser_search"}""", "tools[0]")]
    [InlineData("""{"type":"code_interpreter","container":{"type":"auto"}}""", "tools[0]")]
    [InlineData("""{"type":"mcp","server_url":"https://example.test/mcp"}""", "tools[0]")]
    [InlineData("""{"google_search":{}}""", "tools[0]")]
    [InlineData("""{"type":"function","function":{"name":"f"},"googleSearch":{}}""", "tools[0].googleSearch")]
    [InlineData("\"browser_search\"", "tools[0]")]
    public Task Tool_the_provider_runs_itself_is_refused(string tool, string named) =>
        AssertRefusedAsync($$"""{"model":"fast","messages":[{"role":"user","content":"hi"}],"tools":[{{tool}}]}""", named);

    [Theory]
    // Gemini writes out what a reference points to, every time: 928 bytes of nested references were billed 4,605 tokens,
    // and each level of nesting multiplies it.
    [InlineData("tools", """[{"type":"function","function":{"name":"f","parameters":{"$defs":{"d":{"type":"string"}},"properties":{"a":{"$ref":"#/$defs/d"}}}}}]""", "tools[0].function.parameters.properties.a.$ref")]
    [InlineData("tools", """[{"type":"function","function":{"name":"f","parameters":{"properties":{"a":{"type":"string"},"b":{"anyOf":[{"$ref":"#/properties/a"}]}}}}}]""", "tools[0].function.parameters.properties.b.anyOf[0].$ref")]
    [InlineData("functions", """[{"name":"f","parameters":{"properties":{"a":{"$ref":"#/$defs/d"}}}}]""", "functions[0].parameters.properties.a.$ref")]
    [InlineData("response_format", """{"type":"json_schema","json_schema":{"name":"x","schema":{"properties":{"a":{"$ref":"#/$defs/d"}}}}}""", "response_format.json_schema.schema.properties.a.$ref")]
    public Task Schema_reference_is_refused(string field, string value, string named) =>
        AssertRefusedAsync($$"""{"model":"fast","messages":[{"role":"user","content":"hi"}],"{{field}}":{{value}}}""", named);

    [Theory]
    [InlineData("""{"type":"browser_search"}""")]
    [InlineData("""{"type":"mcp","server_label":"x"}""")]
    [InlineData("""{"type":"function","function":{"name":"f"},"googleSearch":{}}""")]
    public Task Tool_choice_that_is_not_a_function_is_refused(string choice) =>
        AssertRefusedAsync($$"""{"model":"fast","messages":[{"role":"user","content":"hi"}],"tool_choice":{{choice}}}""", "tool_choice");

    [Theory]
    [InlineData("""{"role":"assistant","content":null,"audio":{"id":"audio_abc123"}}""", "messages[0].audio")]
    [InlineData("""{"role":"user","content":"hi","attachments":[{"file_id":"file-abc123"}]}""", "messages[0].attachments")]
    [InlineData("""{"role":"user","content":{"type":"image_url","image_url":{"url":"https://example.test/cat.png"}}}""", "messages[0].content")]
    [InlineData("""{"role":"user","content":"hi","name":{"file_uri":"x"}}""", "messages[0].name")]
    [InlineData("""{"role":"assistant","tool_calls":[{"id":"1","type":"custom","custom":{"name":"f","input":"x"}}]}""", "messages[0].tool_calls[0]")]
    [InlineData("""{"role":"assistant","tool_calls":[{"id":"1","type":"function","function":{"name":"f","arguments":"{}"},"extra_content":{"google":{"file_uri":"x"}}}]}""", "messages[0].tool_calls[0].extra_content")]
    // Neither refused nor counted, these would carry a prompt for free.
    [InlineData("""{"role":"assistant","tool_calls":[{"id":"1","type":"function","function":{"name":"f","arguments":"{}","notes":"a whole prompt"}}]}""", "messages[0].tool_calls[0].function.notes")]
    [InlineData("""{"role":"assistant","tool_calls":[{"id":"1","index":"a whole prompt","type":"function","function":{"name":"f","arguments":"{}"}}]}""", "messages[0].tool_calls[0].index")]
    [InlineData("""{"role":"assistant","tool_calls":[{"id":{"file_uri":"x"},"type":"function","function":{"name":"f","arguments":"{}"}}]}""", "messages[0].tool_calls[0].id")]
    [InlineData("""{"role":"assistant","function_call":{"name":"f","arguments":"{}","notes":"a whole prompt"}}""", "messages[0].function_call.notes")]
    [InlineData("\"a bare string\"", "messages[0]")]
    public Task Message_field_that_may_refer_to_content_elsewhere_is_refused(string message, string named) =>
        AssertRefusedAsync($$"""{"model":"fast","messages":[{{message}}]}""", named);

    [Fact]
    public async Task A_long_field_name_is_shortened_in_the_error()
    {
        // 63 letters, then an emoji: the cut must not leave half of it.
        var name = new string('x', 63) + "😀" + new string('y', 1000);

        await AssertRefusedAsync(
            $$"""{"model":"fast","messages":[{"role":"user","content":"hi"}],"{{name}}":1}""", $"'{new string('x', 63)}…'");
    }

    [Fact]
    public async Task Known_fields_reach_the_provider_unchanged()
    {
        // What real clients send: sampling and reasoning settings, tools with their history, and an assistant message
        // replayed the way the OpenAI SDK dumps it, with its nulls and empty lists.
        const string Body = """
            {"model":"fast","temperature":0.2,"top_p":0.9,"seed":7,"stop":["END"],"user":"u-1","n":1,"max_tokens":50,
             "presence_penalty":0,"frequency_penalty":0,"logit_bias":{"50256":-100},"logprobs":false,"reasoning_effort":"low",
             "include_reasoning":false,"parallel_tool_calls":true,"tool_choice":{"type":"function","function":{"name":"f"}},
             "response_format":{"type":"json_object"},"service_tier":"auto","metadata":{"app":"demo"},"stream":false,
             "stream_options":null,"modalities":null,"documents":[],"top_k":40,"min_p":0.1,"top_logprobs":null,
             "verbosity":"low","reasoning_format":"parsed","disable_tool_validation":false,"store":false,
             "safety_identifier":"s-1","prompt_cache_key":"k","prompt_cache_retention":"24h",
             "functions":[{"name":"f","parameters":{"type":"object"}}],"function_call":"auto",
             "tools":[{"type":"function","function":{"name":"f","description":"d","strict":true,
               "parameters":{"type":"object","properties":{"$ref":{"type":"string"}}}}}],
             "messages":[
               {"role":"system","content":"s"},
               {"role":"user","name":"ada","content":[{"type":"text","text":"hi"}]},
               {"role":"assistant","content":null,"refusal":null,"annotations":[],"audio":null,"function_call":null,"reasoning":"think",
                "tool_calls":[{"index":0,"id":"c1","type":"function","function":{"name":"f","arguments":"{}"},
                               "extra_content":{"google":{"thought_signature":"c2lnbmF0dXJl"}}}]},
               {"role":"tool","tool_call_id":"c1","content":"ok"},
               {"role":"assistant","content":"","reasoning_content":"think","extra_content":{"google":{"thought":true}}},
               {"role":"assistant","content":[{"type":"refusal","refusal":"No."}]},
               {"role":"assistant","content":null,"function_call":{"name":"f","arguments":"{}"}},
               {"role":"function","name":"f","content":"ok"}]}
            """;
        var primary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary);

        using var response = await gateway.PostAsync(Body);

        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(CancellationToken));
        var expected = JsonNode.Parse(Body)!.AsObject();
        expected["model"] = "primary-fast-model";
        var sent = Assert.Single(primary.Requests).Body;
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(sent)), sent);
    }

    private async Task AssertRefusedAsync(string body, string named)
    {
        var primary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary);

        using var response = await gateway.PostAsync(body);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadRequest, "invalid_request_error", "invalid_request");
        // The client learns which field to drop.
        var error = JsonNode.Parse(await response.Content.ReadAsStringAsync(CancellationToken))!["error"]!;
        Assert.Contains(named, (string)error["message"]!, StringComparison.Ordinal);
        Assert.Empty(primary.Requests);
        Assert.Null(await gateway.FindUsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(400, row.StatusCode);
        Assert.Equal("invalid_request", row.ErrorCode);
    }
}
