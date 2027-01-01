using System.Net;
using System.Text.Json;
using Hermes.Core;
using static Hermes.Runtime.Tests.ProviderFixture;

namespace Hermes.Runtime.Tests;

public sealed partial class ReasoningReplayTests
{
    private const string Mistral = "https://api.mistral.ai/v1";
    private const string MistralOpenAI = "https://api.mistral.ai/openai/v1";
    private const string Original = "call_04c3699a572b";
    private const string Mapped = "uzvbkiH61";
    private const string Valid = "c9Abb5ZtX";

    private static ChatMessage[] History(params string[] ids) =>
    [
        .. Prompt,
        new("assistant", "", ids.Select(id => new ToolCall(id, "read_file", "{}")).ToArray(), Reasoning: "private-old"),
        .. ids.Select((id, i) => new ChatMessage("tool", $"receipt-{i}", ToolCallId: id, ToolName: "read_file")),
        new("user", "continue")
    ];

    private static async Task<JsonElement> MistralRequest(string endpoint, ChatMessage[] history, string model = "alias")
    {
        using var wire = new ProviderFixture();
        wire.AddJson(Reply(Chat));
        await wire.Provider(Chat, endpoint, model).CompleteAsync(history, Tools, _ => { }, cancellationToken: Token);
        return Assert.Single(wire.Requests).Body.GetProperty("messages");
    }

    [Theory]
    [InlineData(Mistral)]
    [InlineData(MistralOpenAI)]
    [InlineData("https://codestral.mistral.ai/v1")]
    public async Task OriginalMistralExampleProjectsCallAndReceiptWithoutChangingHistory(string endpoint)
    {
        var history = History(Valid, Original);
        string before = JsonSerializer.Serialize(history);
        var messages = await MistralRequest(endpoint, history);
        var calls = messages[2].GetProperty("tool_calls");
        Assert.Equal(Valid, calls[0].GetProperty("id").GetString());
        Assert.Equal(Valid, messages[3].GetProperty("tool_call_id").GetString());
        Assert.Equal(Mapped, calls[1].GetProperty("id").GetString());
        Assert.Equal(Mapped, messages[4].GetProperty("tool_call_id").GetString());
        Assert.DoesNotContain("private-old", messages.GetRawText());
        Assert.Equal(before, JsonSerializer.Serialize(history));
    }

    [Theory]
    [InlineData("https://api.mistral.ai.example.test/v1")]
    [InlineData("https://api.mistral.ai:8443/v1")]
    [InlineData("http://localhost:11434/v1")]
    [InlineData(Router)]
    public async Task ModelOrHostSubstringAloneDoesNotRemapCallIds(string endpoint)
    {
        var messages = await MistralRequest(endpoint, History(Original), "mistral-large");
        Assert.Equal(Original, messages[2].GetProperty("tool_calls")[0].GetProperty("id").GetString());
        Assert.Equal(Original, messages[3].GetProperty("tool_call_id").GetString());
    }

    [Fact]
    public async Task ValidOriginalsWinCollisionsEvenWhenLaterAndDuplicatePairsRemainDistinct()
    {
        var history = History(Original, Mapped, Original, Valid, Valid, "Łódź_123", "", "abc_def42");
        var first = await MistralRequest(Mistral, history);
        var second = await MistralRequest(Mistral, history);
        Assert.Equal(first.GetRawText(), second.GetRawText());
        var calls = first[2].GetProperty("tool_calls");
        var ids = new HashSet<string>();
        Assert.Equal(8, calls.GetArrayLength());
        Assert.Equal(Mapped, calls[1].GetProperty("id").GetString());
        Assert.Equal(Valid, calls[3].GetProperty("id").GetString());
        for (int i = 0; i < calls.GetArrayLength(); i++)
        {
            string? id = calls[i].GetProperty("id").GetString();
            Assert.Matches("^[a-zA-Z0-9]{9}$", id);
            Assert.True(ids.Add(id!));
            Assert.Equal(id, first[i + 3].GetProperty("tool_call_id").GetString());
            Assert.Equal($"receipt-{i}", first[i + 3].GetProperty("content").GetString());
        }
    }

    [Fact]
    public async Task AUserToolEnvelopeCannotBecomeAnAssistantCall()
    {
        using var wire = new ProviderFixture();
        ChatMessage[] malformed = [new("user", "bad", [new ToolCall(Original, "read_file", "{}")])];
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            wire.Provider(Chat, Mistral).CompleteAsync(malformed, Tools, _ => { }, cancellationToken: Token));
        Assert.Empty(wire.Requests);
    }

    [Theory]
    [InlineData(Mistral, true)]
    [InlineData(MistralOpenAI, false)]
    [InlineData("https://api.mistral.ai/openai", false)]
    public async Task TypedMistralThinkingUsesOnlyTheActiveSchemaAndRetainsVisibleText(string endpoint, bool native)
    {
        using var wire = new ProviderFixture();
        wire.AddStream(ChatEvents(
            new { content = new[] { new { type = "thinking", thinking = new[] { new { type = "text", text = "private " } } } } },
            new { content = new[] { new { type = "reasoning", text = "one" } } },
            new { content = new[] { new { type = "thinking", thinking = " two" } } },
            new { content = "Visible", tool_calls = new[] { SignedTool(id: Original) } }));
        wire.AddJson(Reply(Chat));
        var turn = new Turn();
        await turn.Run(wire.Provider(Chat, endpoint));
        Assert.Equal(Original, Assert.Single(turn.Effects).Id);
        Assert.Equal(Original, Assert.Single(turn.Rows[0].ToolCalls!).Id);
        var assistant = Assistant(wire);
        Assert.Equal(Mapped, assistant.GetProperty("tool_calls")[0].GetProperty("id").GetString());
        Assert.Equal("VisibleAll done", turn.Display.ToString());
        Assert.DoesNotContain("private", JsonSerializer.Serialize(turn.Rows));
        Assert.DoesNotContain("private-signature", assistant.GetRawText());
        var content = assistant.GetProperty("content");
        if (native)
        {
            Assert.False(assistant.TryGetProperty("reasoning_content", out _));
            Assert.Equal(2, content.GetArrayLength());
            Assert.Equal("thinking", content[0].GetProperty("type").GetString());
            Assert.Equal("private one two", content[0].GetProperty("thinking")[0].GetProperty("text").GetString());
            Assert.Equal("Visible", content[1].GetProperty("text").GetString());
        }
        else
        {
            Assert.Equal("Visible", content.GetString());
            Assert.Equal("private one two", assistant.GetProperty("reasoning_content").GetString());
        }
    }

    [Theory]
    [InlineData("""{"type":"thinking","thinking":"private","signature":"signed"}""")]
    [InlineData("""{"type":"thinking","thinking":{"text":"private"}}""")]
    [InlineData("""{"type":"reasoning","text":false}""")]
    [InlineData("""{"type":"thinking","thinking":[{"type":"image","text":"private"}]}""")]
    [InlineData("""{"type":"thinking","thinking":[{"type":"text","text":"private","data":"opaque"}]}""")]
    [InlineData("""{"type":"redacted_thinking","data":"private"}""")]
    public async Task SignedOrMalformedMistralThinkingCannotBecomePlainReplay(string invalid)
    {
        using var wire = new ProviderFixture();
        wire.AddJson(ChatReply(new
        {
            content = new object[]
            {
                new { type = "thinking", thinking = "private-prefix" },
                JsonSerializer.Deserialize<JsonElement>(invalid),
                new { type = "text", text = "Visible" }
            },
            tool_calls = new[] { SignedTool() }
        }));
        wire.AddJson(Reply(Chat));
        var turn = new Turn();
        await turn.Run(wire.Provider(Chat, Mistral));
        Assert.Equal("VisibleAll done", turn.Display.ToString());
        Assert.DoesNotContain("private", Assistant(wire).GetRawText() + JsonSerializer.Serialize(turn.Rows));
        Assert.Equal("Visible", Assistant(wire).GetProperty("content").GetString());
    }

    [Fact]
    public async Task MistralFallbackCannotExportTypedThinkingOrReplaceTheStoredToolId()
    {
        using var primary = new ProviderFixture();
        using var backup = new ProviderFixture();
        primary.AddJson(ChatReply(new
        {
            content = new[] { new { type = "thinking", thinking = "private-thought" } },
            tool_calls = new[] { SignedTool(id: Original) }
        }));
        primary.AddJson("{}", HttpStatusCode.BadGateway);
        backup.AddJson(Reply(Chat));
        var provider = new FallbackChatProvider(primary.Provider(Chat, Mistral), "test", [new(Chat, Router, "test")],
            options => backup.Provider(options.Kind, options.BaseUrl), (_, _) => Task.FromResult(true));
        var turn = new Turn();
        await turn.Run(provider);
        Assert.Contains("private-thought", Assistant(primary).GetRawText());
        var receipt = Assistant(backup, 0).GetProperty("tool_calls")[0].GetProperty("id");
        Assert.Equal(Original, receipt.GetString());
        Assert.DoesNotContain("private", Assistant(backup, 0).GetRawText() + JsonSerializer.Serialize(turn.Rows));
    }
}
