using System.Text;
using System.Text.Json;
using Hermes.Core;
using static Hermes.Runtime.Tests.ProviderFixture;

namespace Hermes.Runtime.Tests;

public sealed class ToolStreamCompletionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string First = """{"name":"first"}""";
    public enum Ending { Success, Dropped, Interrupted, Incomplete, CutInput }

    // One complete tool may already be pending when the second loses its arguments.
    private static string Stream(ProviderKind kind, Ending end, bool mixed, string? arguments = "")
    {
        var stream = new StringBuilder();
        void Event(object frame) => stream.Append("data: ").Append(JsonSerializer.Serialize(frame)).Append("\n\n");
        void Done() => stream.Append("data: [DONE]\n\n");
        int last = mixed ? 1 : 0;
        string? Args(int index) => index != last ? First : end == Ending.CutInput ? """{"name":""" : arguments;
        switch (kind)
        {
            case ProviderKind.ChatCompletions:
                Event(new
                {
                    choices = new[]
                    {
                        new
                        {
                            delta = new
                            {
                                content = "Looking λ",
                                tool_calls = Enumerable.Range(0, last + 1).Select(index => new
                                {
                                    index, id = "call_" + index, function = new { name = "read_file", arguments = Args(index) }
                                })
                            },
                            finish_reason = end switch
                            {
                                Ending.Dropped or Ending.Interrupted => null,
                                Ending.Incomplete => "length",
                                _ => "tool_calls"
                            }
                        }
                    },
                    usage = new { prompt_tokens = 13, completion_tokens = 5 }
                });
                if (end != Ending.Interrupted) Done();
                break;
            case ProviderKind.Anthropic:
                Event(new { type = "message_start", message = new { usage = new { input_tokens = 13, output_tokens = 5 } } });
                Event(new { type = "content_block_start", index = 0, content_block = new { type = "text", text = "Looking λ" } });
                for (int i = 0; i <= last; i++)
                {
                    Event(new { type = "content_block_start", index = i + 1,
                        content_block = new { type = "tool_use", id = "call_" + i, name = "read_file", input = new { } } });
                    if (Args(i) is { Length: > 0 } json)
                        Event(new { type = "content_block_delta", index = i + 1,
                            delta = new { type = "input_json_delta", partial_json = json } });
                }
                if (end != Ending.Dropped)
                    Event(new { type = "message_delta", delta = new { stop_reason = end == Ending.Incomplete ? "max_tokens" : "tool_use" } });
                if (end != Ending.Interrupted)
                    Event(new { type = "message_stop" });
                break;
            case ProviderKind.Responses:
                Event(new { type = "response.output_text.delta", output_index = 0, delta = "Looking λ" });
                for (int i = 0; i <= last; i++)
                {
                    Event(new { type = "response.output_item.added", output_index = i + 1,
                        item = new { type = "function_call", id = "fc_" + i, call_id = "call_" + i, name = "read_file", arguments = "" } });
                    if (Args(i) is { Length: > 0 } json)
                        Event(new { type = "response.function_call_arguments.delta", item_id = "fc_" + i, delta = json });
                }
                if (end == Ending.Dropped) Done();
                else if (end != Ending.Interrupted)
                {
                    string status = end == Ending.Incomplete ? "incomplete" : "completed";
                    Event(new { type = "response." + status, response = new { status, usage = new { input_tokens = 13, output_tokens = 5 } } });
                }
                break;
        }
        return stream.ToString();
    }

    [Theory]
    [InlineData(ProviderKind.ChatCompletions)]
    [InlineData(ProviderKind.Anthropic)]
    [InlineData(ProviderKind.Responses)]
    public async Task ConfirmedBatchMayContainAGenuineArgumentlessTool(ProviderKind kind)
    {
        foreach (var input in new[] { null, "", " ", "null", "{}" })
        {
            using var wire = new ProviderFixture();
            wire.AddStream(Stream(kind, Ending.Success, mixed: true, input));
            wire.AddJson(Reply(kind));
            var executed = new List<ToolCall>();
            var history = new List<ChatMessage>();
            var result = await new AgentLoop(wire.Provider(kind)).RunAsync(Prompt, Tools,
                (call, _) => { executed.Add(call); return Task.FromResult(new ToolResult("ok")); },
                row => { history.Add(row); return Task.CompletedTask; }, _ => { }, cancellationToken: Token);

            Assert.Equal("All done", result.Content);
            Assert.Equal([new ToolCall("call_0", "read_file", First), new ToolCall("call_1", "read_file", "{}")], executed);
            Assert.Equal(executed, history[0].ToolCalls);
            Assert.Equal(["call_0", "call_1"], history.Where(x => x.Role == "tool").Select(x => x.ToolCallId));
            Assert.Equal(2, wire.Requests.Count);
        }
    }

    [Theory]
    [InlineData(ProviderKind.ChatCompletions, Ending.Dropped)]
    [InlineData(ProviderKind.Anthropic, Ending.Dropped)]
    [InlineData(ProviderKind.Responses, Ending.Dropped)]
    [InlineData(ProviderKind.ChatCompletions, Ending.Interrupted)]
    [InlineData(ProviderKind.Anthropic, Ending.Interrupted)]
    [InlineData(ProviderKind.Responses, Ending.Interrupted)]
    [InlineData(ProviderKind.ChatCompletions, Ending.Incomplete)]
    [InlineData(ProviderKind.Anthropic, Ending.Incomplete)]
    [InlineData(ProviderKind.Responses, Ending.Incomplete)]
    [InlineData(ProviderKind.ChatCompletions, Ending.CutInput)]
    [InlineData(ProviderKind.Anthropic, Ending.CutInput)]
    [InlineData(ProviderKind.Responses, Ending.CutInput)]
    public async Task IncompleteBatchSuppressesAllCallsAndPreservesOnlyVisibleText(ProviderKind kind, Ending end)
    {
        foreach (bool mixed in new[] { true, false })
        foreach (var input in end == Ending.Dropped ? new[] { "", " ", "null", null } : new[] { "{}" })
        {
            using var wire = new ProviderFixture();
            wire.AddStream(Stream(kind, end, mixed, input));
            wire.AddJson(Reply(kind));
            var usage = new List<TokenUsage>();
            var history = new List<ChatMessage>();
            var visible = new StringBuilder();
            int effects = 0;
            var provider = new FallbackChatProvider(wire.Provider(kind), "test",
                [new(kind, "https://alternate.test", "alternate")],
                _ => throw new InvalidOperationException("Unexpected switch."),
                (_, _) => throw new InvalidOperationException("Unexpected approval."));
            var error = await Record.ExceptionAsync(() => new AgentLoop(provider).RunAsync(Prompt, Tools,
                (_, _) => { effects++; return Task.FromResult(new ToolResult("unexpected")); },
                row => { history.Add(row); return Task.CompletedTask; }, text => visible.Append(text),
                onUsage: usage.Add, cancellationToken: Token));
            Assert.Equal(0, effects);
            Assert.IsType<InvalidDataException>(error);
            Assert.Equal("Looking λ", visible.ToString());
            Assert.Equal(new ChatMessage("assistant", "Looking λ", IsError: true), Assert.Single(history));
            Assert.Single(wire.Requests);
            if (kind == ProviderKind.Responses && end is Ending.Dropped or Ending.Interrupted)
                Assert.Empty(usage);
            else
                Assert.Equal(new TokenUsage(13, 5), Assert.Single(usage));
        }
    }
}
