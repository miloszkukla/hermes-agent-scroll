using System.Text;
using Hermes.Core;
using static Hermes.Runtime.Tests.ProviderFixture;

namespace Hermes.Runtime.Tests;

public sealed class StreamingTests
{
    [Fact]
    public async Task ChatStreamsFragmentedUnicodeAndIndexedCallsWithUsageAfterFinish()
    {
        using var wire = new ProviderFixture();
        wire.AddStream("""
            : ping

            data: {"choices":[{"index":0,"delta":{"role":"assistant","reasoning_content":"summary"}}]}

            data: {"choices":[{"index":0,"delta":{"content":"Łódź "}},{"index":1,"delta":{"content":"ignored"}}]}

            data: {"choices":[{"delta":{"content":"✓","tool_calls":[{"index":1,"id":"second","function":{"name":"read_file","arguments":"{\"name\":"}},{"index":0,"id":"first","function":{"name":"read_","arguments":"{\"name\":\"a"}}]}}]}

            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"name":"file","arguments":"\"}"}},{"index":1,"function":{"arguments":"\"b\"}"}}]},"finish_reason":"tool_calls"}]}

            data: {"choices":[],"usage":{"prompt_tokens":52,"completion_tokens":9,"prompt_tokens_details":{"cached_tokens":33}}}

            data: [DONE]

            """ + "\n");
        var progress = new List<string>();
        var tokens = new List<TokenUsage>();
        var message = await wire.Provider(ProviderKind.ChatCompletions).CompleteAsync(
            Prompt, Tools, progress.Add, tokens.Add, TestContext.Current.CancellationToken);

        Assert.Equal(["Łódź ", "✓"], progress);
        Assert.Equal("Łódź ✓", message.Content);
        Assert.Equal("summary", message.Reasoning);
        Assert.Equal(new TokenUsage(52, 9, 33), Assert.Single(tokens));
        Assert.Equal([new ToolCall("first", "read_file", """{"name":"a"}"""),
            new ToolCall("second", "read_file", """{"name":"b"}""")], message.ToolCalls);
        var request = Assert.Single(wire.Requests);
        Assert.Equal("/api/v1/chat/completions", request.Url.AbsolutePath);
        Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
        Assert.Equal("test-secret", request.Headers.Authorization?.Parameter);
        Assert.Equal("read_file", request.Body.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString());
        Assert.True(request.Body.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
    }

    [Fact]
    public async Task ResponsesUsesCallIdAndDoesNotRepeatTerminalSnapshots()
    {
        using var wire = new ProviderFixture();
        wire.AddStream("""
            event: response.output_text.delta
            data: {"output_index":0,"content_index":0,"delta":"Work"}

            data: {"type":"response.output_text.done","output_index":0,"content_index":0,"text":"Working"}

            data: {"type":"response.output_item.done","output_index":0,"item":{"id":"msg_a","type":"message","content":[{"type":"output_text","text":"Working"}]}}

            data: {"type":"response.output_item.added","output_index":1,"item":{"id":"fc_noncanonical","call_id":"call_wanted","type":"function_call","name":"read_file","arguments":""}}

            data: {"type":"response.function_call_arguments.delta","item_id":"fc_noncanonical","delta":"{\"name\":"}

            data: {"type":"response.function_call_arguments.delta","output_index":1,"delta":"\"file\"}"}

            data: {"type":"response.function_call_arguments.done","output_index":1,"arguments":"{\"name\":\"file\"}"}

            data: {"type":"response.completed","response":{"status":"completed","usage":{"input_tokens":11,"output_tokens":22,"input_tokens_details":{"cached_tokens":5}},"output":[{"type":"message","id":"msg_a","content":[{"type":"output_text","text":"Working"}]},{"type":"function_call","id":"fc_noncanonical","call_id":"call_wanted","name":"read_file","arguments":"{\"name\":\"file\"}"}]}}

            """ + "\n");
        var progress = new StringBuilder();
        var tokens = new List<TokenUsage>();
        var message = await wire.Provider(ProviderKind.Responses, effort: "medium").CompleteAsync(
            Prompt, Tools, s => progress.Append(s), tokens.Add, TestContext.Current.CancellationToken);

        Assert.Equal("Working", message.Content);
        Assert.Equal(message.Content, progress.ToString());
        Assert.Equal(new ToolCall("call_wanted", "read_file", """{"name":"file"}"""), Assert.Single(message.ToolCalls!));
        Assert.Equal(new TokenUsage(11, 22, 5), Assert.Single(tokens));
        var request = Assert.Single(wire.Requests);
        Assert.Equal("/api/v1/responses", request.Url.AbsolutePath);
        Assert.False(request.Body.GetProperty("store").GetBoolean());
        Assert.Equal("medium", request.Body.GetProperty("reasoning").GetProperty("effort").GetString());
        Assert.Equal("read_file", request.Body.GetProperty("tools")[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task AnthropicStreamsBlocksAndCombinesSeparateUsageReports()
    {
        using var wire = new ProviderFixture();
        wire.AddStream("""
            event: message_start
            data: {"message":{"usage":{"input_tokens":12,"cache_read_input_tokens":4,"cache_creation_input_tokens":2,"output_tokens":1}}}

            data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":"I "}}

            data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"will look."}}

            data: {"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"toolu_abc","name":"read_file","input":{}}}

            data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{\"name\":"}}

            data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"\"demo\"}"}}

            data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":11}}

            data: {"type":"message_stop"}

            """ + "\n");
        var tokens = new List<TokenUsage>();
        var progress = new List<string>();
        var message = await wire.Provider(ProviderKind.Anthropic, "https://example.test", "claude-sonnet-4-6", "high")
            .CompleteAsync(Prompt, Tools, progress.Add, tokens.Add, TestContext.Current.CancellationToken);

        Assert.Equal("I will look.", message.Content);
        Assert.Equal(["I ", "will look."], progress);
        Assert.Equal(new TokenUsage(18, 11, 4), Assert.Single(tokens));
        Assert.Equal(new ToolCall("toolu_abc", "read_file", """{"name":"demo"}"""), Assert.Single(message.ToolCalls!));
        var request = Assert.Single(wire.Requests);
        Assert.Equal("/v1/messages", request.Url.AbsolutePath);
        Assert.Null(request.Headers.Authorization);
        Assert.Equal("test-secret", Assert.Single(request.Headers.GetValues("x-api-key")));
        Assert.Equal("2023-06-01", Assert.Single(request.Headers.GetValues("anthropic-version")));
        Assert.Equal("adaptive", request.Body.GetProperty("thinking").GetProperty("type").GetString());
        Assert.Equal("fixed", request.Body.GetProperty("system").GetString());
        Assert.Equal(1, request.Body.GetProperty("messages").GetArrayLength());
        Assert.Equal("object", request.Body.GetProperty("tools")[0].GetProperty("input_schema").GetProperty("type").GetString());
    }

    [Theory]
    [InlineData(ProviderKind.ChatCompletions, "/v1/chat/completions")]
    [InlineData(ProviderKind.Responses, "/v1/responses")]
    [InlineData(ProviderKind.Anthropic, "/v1/messages")]
    public async Task HandlesNonStreamingRepliesWithoutDuplicatingEndpoint(ProviderKind kind, string path)
    {
        using var wire = new ProviderFixture();
        wire.AddJson(Reply(kind));
        var progress = new List<string>();
        var row = await wire.Provider(kind, "https://example.test" + path + "/")
            .CompleteAsync(Prompt, [], progress.Add, cancellationToken: TestContext.Current.CancellationToken);
        var request = Assert.Single(wire.Requests);
        Assert.Equal(path, request.Url.AbsolutePath);
        Assert.False(request.Body.TryGetProperty("tools", out _));
        Assert.Equal("All done", row.Content);
        Assert.Equal(row.Content, Assert.Single(progress));
    }

    [Theory]
    [InlineData(ProviderKind.ChatCompletions, """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"i","function":{"name":"read_file","arguments":"{}"}}]}}]}""")]
    [InlineData(ProviderKind.ChatCompletions, """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"i","function":{"name":"read_file","arguments":"{}"}}]},"finish_reason":"length"}]}""")]
    [InlineData(ProviderKind.Anthropic, """{"type":"content_block_start","index":1,"content_block":{"type":"tool_use","name":"read_file","id":"i","input":{}}}""")]
    [InlineData(ProviderKind.Responses, """{"type":"response.incomplete","response":{"status":"incomplete","output":[{"type":"function_call","name":"read_file","call_id":"i","arguments":"{}"}]}}""")]
    [InlineData(ProviderKind.Responses, """{"type":"response.failed","response":{"error":{"message":"private"}}}""")]
    [InlineData(ProviderKind.ChatCompletions, """{"error":{"message":"private"}}""")]
    [InlineData(ProviderKind.Anthropic, "broken")]
    public async Task IncompleteAndFailedStreamsNeverRunTools(ProviderKind kind, string data)
    {
        using var wire = new ProviderFixture();
        wire.AddStream("data: " + data + "\n\n");
        int effects = 0;
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            new AgentLoop(wire.Provider(kind)).RunAsync(Prompt, Tools,
                (_, _) => { effects++; return Task.FromResult(new ToolResult("unexpected")); },
                _ => Task.CompletedTask, _ => { }, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(0, effects);
        Assert.DoesNotContain("private", error.Message);
        Assert.Single(wire.Requests);
    }
}
