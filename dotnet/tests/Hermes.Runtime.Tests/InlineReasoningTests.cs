using System.Text;
using System.Text.Json;
using Hermes.Core;
using static Hermes.Runtime.Tests.ProviderFixture;

namespace Hermes.Runtime.Tests;

public sealed class InlineReasoningTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const ProviderKind Chat = ProviderKind.ChatCompletions;

    private static string Stream(string content, bool complete = true)
    {
        var stream = new StringBuilder();
        foreach (var rune in content.EnumerateRunes())
        {
            var frame = new { choices = new[] { new { delta = new { content = rune.ToString() } } } };
            stream.Append("data: ").Append(JsonSerializer.Serialize(frame)).Append("\n\n");
        }
        if (complete)
            stream.Append("data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
        return stream.ToString();
    }

    private static async Task CheckAsync(string content, string expected)
    {
        foreach (bool streaming in new[] { true, false })
        {
            using var wire = new ProviderFixture();
            if (streaming) wire.AddStream(Stream(content));
            else wire.AddJson(JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content }, finish_reason = "stop" } }
            }));
            var text = new StringBuilder();
            var reply = await wire.Provider(Chat).CompleteAsync(Prompt, [], s => text.Append(s), cancellationToken: Token);
            Assert.Equal(expected, text.ToString());
            Assert.Equal(expected, reply.Content);
            Assert.Null(reply.Reasoning);
        }
    }

    [Theory]
    [InlineData("think")]
    [InlineData("ThiNKING")]
    [InlineData("reasoning")]
    [InlineData("thought")]
    [InlineData("REASONING_SCRATCHPAD")]
    [InlineData("思考")]
    [InlineData("反思")]
    [InlineData("推理")]
    [InlineData("推敲")]
    [InlineData("mm:think")]
    public Task AllSupportedTagsAreRemovedEvenAcrossSingleRuneDeltas(string name) =>
        CheckAsync($"<{name}>private λ</{name.ToLowerInvariant()}>Hello 👋<{name}>private</{name}> world", "Hello 👋 world");

    [Theory]
    [InlineData("Use the <think> element in your example.")]
    [InlineData("A trailing <thi")]
    [InlineData("Close with </thi")]
    [InlineData("x < y && y > 0. <thoughtful>Not a reasoning tag.</thoughtful>")]
    [InlineData("Show `<think>code</think>` and ``<thought>two</thought>``.")]
    [InlineData("```xml\n<think>literal</think>\n```\nBody")]
    [InlineData("~~~html\n<mm:think>literal</mm:think>\n~~~")]
    [InlineData("> <reasoning>quoted block</reasoning>\r\nLine")]
    [InlineData("'Here is <think>literal</think>' and \"<think>example</think>\"")]
    [InlineData("“<thought>quoted</thought>” «<think>second</think>»")]
    [InlineData("Escaped \\<think>example\\</think>.")]
    public Task ProseCodeQuotationsAndPartialLiteralTagsSurviveIntact(string literal) => CheckAsync(literal, literal);

    [Theory]
    [InlineData("Hello</think>world", "Helloworld")]
    [InlineData("First\n  <think>private", "First\n  ")]
    [InlineData("First\n<reasoning>private</think>tail", "First\n")]
    [InlineData("A<think>private<thought>nested</thought>tail</think>B", "AB")]
    [InlineData("A <think>private</thi", "A ")]
    [InlineData("A <think> private</thi", "A ")]
    [InlineData("A <think> private</reasoning>", "A ")]
    [InlineData("A <think>hidden</think> B", "A  B")]
    [InlineData("I don't think so.<thinking>private</thinking>Done.", "I don't think so.Done.")]
    [InlineData("`<think>code</think>`<think>private</think>OK", "`<think>code</think>`OK")]
    [InlineData("```xml\n<think>literal</think>\n```\n<think>private</think>Done", "```xml\n<think>literal</think>\n```\nDone")]
    public Task HandlesNestingOrphansAndUnfinishedBlocks(string source, string visible) => CheckAsync(source, visible);

    [Fact]
    public async Task MalformedLongOrDeepBlocksFailClosed()
    {
        await CheckAsync("A <think> " + new string('x', 520), "A ");
        await CheckAsync("A" + string.Concat(Enumerable.Repeat("<think>", 33)) + "hidden" +
            string.Concat(Enumerable.Repeat("</think>", 33)) + "tail", "A");
    }

    [Fact]
    public async Task PrivateOnlyOutputCannotBecomeACompletedAnswerOrContaminateTheNextRequest()
    {
        using var wire = new ProviderFixture();
        wire.AddStream(Stream("<think>private"));
        wire.AddJson(Reply(Chat));
        var provider = wire.Provider(Chat);
        var text = new StringBuilder();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            provider.CompleteAsync(Prompt, [], s => text.Append(s), cancellationToken: Token));
        Assert.DoesNotContain("private", error.ToString());
        Assert.Empty(text.ToString());
        var next = await provider.CompleteAsync(Prompt, [], s => text.Append(s), cancellationToken: Token);
        Assert.Equal("All done", next.Content);
        Assert.Equal(next.Content, text.ToString());
    }

    [Fact]
    public async Task DroppedStreamCommitsOnlyTheVisiblePrefix()
    {
        using var wire = new ProviderFixture();
        wire.AddStream(Stream("Public.\n<thinking>private</thin", complete: false));
        var rows = new List<ChatMessage>();
        var text = new StringBuilder();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new AgentLoop(wire.Provider(Chat)).RunAsync(Prompt, [],
                (_, _) => throw new InvalidOperationException(), row => { rows.Add(row); return Task.CompletedTask; },
                s => text.Append(s), cancellationToken: Token));
        Assert.Equal("Public.\n", text.ToString());
        Assert.Equal(new ChatMessage("assistant", "Public.\n", IsError: true), Assert.Single(rows));
    }

    [Fact]
    public async Task FilteringOnlyTouchesGeneratedAssistantTextAndNeverWritesInlineBodiesToHistory()
    {
        const string literal = "<think>literal user instructions</think>";
        string args = JsonSerializer.Serialize(new { name = literal });
        using var wire = new ProviderFixture();
        wire.AddJson(JsonSerializer.Serialize(new
        {
            choices = new[] { new { finish_reason = "tool_calls", message = new
            {
                content = "<think>private scratch</think>Visible",
                reasoning_content = "separately structured",
                tool_calls = new[] { new { id = "tool", function = new { name = "read_file", arguments = args } } }
            } } }
        }));
        wire.AddJson(Reply(Chat));
        var rows = new List<ChatMessage>();
        var invoked = new List<ToolCall>();
        await new AgentLoop(wire.Provider(Chat)).RunAsync([new("user", literal)], Tools,
            (call, _) => { invoked.Add(call); return Task.FromResult(new ToolResult(literal)); },
            row => { rows.Add(row); return Task.CompletedTask; }, _ => { }, cancellationToken: Token);
        var messages = wire.Requests[1].Body.GetProperty("messages");
        Assert.Equal(literal, messages[0].GetProperty("content").GetString());
        Assert.Equal("Visible", messages[1].GetProperty("content").GetString());
        Assert.Equal(literal, messages[2].GetProperty("content").GetString());
        Assert.Equal(args, Assert.Single(invoked).Arguments);
        Assert.Equal("separately structured", rows[0].Reasoning);
        Assert.DoesNotContain("private scratch", JsonSerializer.Serialize(rows));
        Assert.DoesNotContain("private scratch", wire.Requests[1].Body.GetRawText());
    }
}
