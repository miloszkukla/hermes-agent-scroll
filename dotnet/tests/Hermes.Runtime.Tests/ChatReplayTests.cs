using System.Net;
using System.Text.Json;
using Hermes.Core;
using static Hermes.Runtime.Tests.ProviderFixture;

namespace Hermes.Runtime.Tests;

public sealed partial class ReasoningReplayTests
{
    private const ProviderKind Chat = ProviderKind.ChatCompletions;
    private const string Gemini = "https://generativelanguage.googleapis.com/v1beta/openai";
    private const string Router = "https://openrouter.ai/api/v1";
    private const string DeepSeek = "https://api.deepseek.com/v1";

    private static string ChatEvents(params object[] deltas) => string.Concat(deltas.Select(delta =>
        "data: " + JsonSerializer.Serialize(new { choices = new[] { new { delta } } }) + "\n\n")) +
        "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\ndata: [DONE]\n\n";

    private static string ChatReply(object message) => JsonSerializer.Serialize(new
    {
        choices = new[] { new { message, finish_reason = "tool_calls" } }
    });

    private static object SignedTool(string signature = "private-signature", string id = "tool-a", int index = 0) => new
    {
        index, id, type = "function",
        function = new { name = "read_file", arguments = JsonSerializer.Serialize(new { name = id }), thought_signature = "untrusted" },
        extra_content = new { google = new { thought_signature = signature, private_extension = "untrusted" } }
    };

    private static object PrivateChatMessage(string blob = "private-data") => new
    {
        content = "Visible",
        extra_content = new { google = new { thought_signature = blob } },
        reasoning_content = blob,
        reasoning_details = new object[]
        {
            new { type = "reasoning.encrypted", data = blob, arbitrary = "untrusted" },
            new { type = "reasoning.text", text = "first", signature = blob },
            new { type = "reasoning.text", text = "second", signature = blob },
            new { type = "unknown", data = "untrusted" }
        },
        tool_calls = new[] { SignedTool(blob) }
    };

    private static JsonElement Assistant(ProviderFixture wire, int request = 1) => wire.Requests[request].Body
        .GetProperty("messages").EnumerateArray().Single(row => row.GetProperty("role").GetString() == "assistant");

    [Theory]
    [InlineData(Gemini, "alias", true, false, false)]
    [InlineData("https://aiplatform.googleapis.com/v1", "alias", true, false, false)]
    [InlineData(Router, "google/gemini-3-pro", true, true, true)]
    [InlineData(Router, "vendor/alias", false, true, true)]
    [InlineData("https://inference-api.nousresearch.com/v1", "alias", false, true, true)]
    [InlineData("https://api.novita.ai/openai/v1", "alias", false, true, true)]
    [InlineData(DeepSeek, "alias", false, false, true)]
    [InlineData("https://api.moonshot.ai/v1", "alias", false, false, true)]
    [InlineData("https://api.groq.com/openai/v1", "deepseek", false, false, false)]
    [InlineData("https://api.mistral.ai/v1", "gemini", false, false, false)]
    [InlineData("https://api.fireworks.ai/v1", "google/gemma", false, false, false)]
    [InlineData("https://openrouter.ai.example.test/v1", "deepseek", false, false, false)]
    [InlineData("https://generativelanguage.googleapis.com:8500/v1", "gemini-3", false, false, false)]
    [InlineData("http://127.0.0.1:8080/v1", "deepseek", false, false, false)]
    public async Task ChatFieldsFollowExactVerifiedRouteContracts(string origin, string model,
        bool gemini, bool details, bool echo)
    {
        using var wire = new ProviderFixture();
        wire.AddJson(ChatReply(PrivateChatMessage()));
        wire.AddJson(Reply(Chat));
        var turn = new Turn();
        await turn.Run(wire.Provider(Chat, origin, model));
        Assert.Single(turn.Effects);
        Assert.Equal("VisibleAll done", turn.Display.ToString());
        var assistant = Assistant(wire);
        Assert.Equal(gemini, assistant.TryGetProperty("extra_content", out var message));
        var call = Assert.Single(assistant.GetProperty("tool_calls").EnumerateArray());
        Assert.Equal(gemini, call.TryGetProperty("extra_content", out var tool));
        Assert.Equal(details, assistant.TryGetProperty("reasoning_details", out var blocks));
        Assert.Equal(echo, assistant.TryGetProperty("reasoning_content", out var reasoning));
        if (gemini)
        {
            Assert.Equal("private-data", message.GetProperty("google").GetProperty("thought_signature").GetString());
            Assert.Equal("private-data", tool.GetProperty("google").GetProperty("thought_signature").GetString());
        }
        if (details)
        {
            Assert.Equal(3, blocks.GetArrayLength());
            Assert.Equal("private-data", blocks[0].GetProperty("data").GetString());
            Assert.Equal("first", blocks[1].GetProperty("text").GetString());
            Assert.Equal("second", blocks[2].GetProperty("text").GetString());
        }
        if (echo) Assert.Equal("private-data", reasoning.GetString());
        Assert.DoesNotContain("untrusted", assistant.GetRawText());
        if (gemini || details || echo) Assert.DoesNotContain("private", JsonSerializer.Serialize(turn.Rows));
    }

    [Fact]
    public async Task RouterMergesOnlyAdjacentStreamFragmentsAndBackfillsMetadata()
    {
        using var wire = new ProviderFixture();
        wire.AddStream(ChatEvents(
            new { reasoning_details = new[] { new { type = "reasoning.text", text = "private " } } },
            new { reasoning_details = new[] { new { type = "reasoning.text", text = "one", id = "r1", index = 0, format = "v1" } } },
            new { reasoning_details = new[] { new { type = "reasoning.text", signature = "private-signature" } } },
            new { reasoning_details = new[] { new { type = "reasoning.text", text = "two", index = 1 } } },
            new { reasoning_details = new[]
            {
                new { type = "reasoning.encrypted", data = "private-a" },
                new { type = "reasoning.encrypted", data = "private-b" }
            } },
            new { reasoning_details = new[] { new { type = "reasoning.summary", summary = "private " } } },
            new { reasoning_details = new[] { new { type = "reasoning.summary", summary = "summary" } } },
            new { tool_calls = new[] { SignedTool() } }));
        wire.AddJson(Reply(Chat));
        var turn = new Turn();
        await turn.Run(wire.Provider(Chat, Router, "test"));
        var blocks = Assistant(wire).GetProperty("reasoning_details");
        Assert.Equal(5, blocks.GetArrayLength());
        Assert.Equal("private one", blocks[0].GetProperty("text").GetString());
        Assert.Equal("private-signature", blocks[0].GetProperty("signature").GetString());
        Assert.Equal("v1", blocks[0].GetProperty("format").GetString());
        Assert.Equal("r1", blocks[0].GetProperty("id").GetString());
        Assert.Equal(0, blocks[0].GetProperty("index").GetInt32());
        Assert.Equal("two", blocks[1].GetProperty("text").GetString());
        Assert.Equal("private-a", blocks[2].GetProperty("data").GetString());
        Assert.Equal("private-b", blocks[3].GetProperty("data").GetString());
        Assert.Equal("private summary", blocks[4].GetProperty("summary").GetString());
        Assert.Equal("All done", turn.Display.ToString());
        Assert.DoesNotContain("private", JsonSerializer.Serialize(turn.Rows));
    }

    [Fact]
    public async Task GeminiThoughtMarkersHideContentAndLateSignaturesBindToSortedToolSlots()
    {
        using var wire = new ProviderFixture();
        wire.AddStream(ChatEvents(
            new { content = "private thought", extra_content = new { google = new { thought = true } } },
            new { content = "private continuation", extra_content = new { thought = true } },
            new { content = new object[]
            {
                new { type = "text", text = "private typed thought", extra_content = new { thought = true } },
                new { type = "text", text = "Visible" }
            } },
            new { extra_content = new { google = new { thought_signature = "private-message" } } },
            new { tool_calls = new[] { SignedTool(" ", "tool-b", 2), SignedTool("private-a") } },
            new { tool_calls = new[] { new { index = 2, extra_content = new { thought_signature = "private-b" } } } }));
        wire.AddJson(Reply(Chat));
        var turn = new Turn();
        await turn.Run(wire.Provider(Chat, Gemini, "gemini-3"));
        Assert.Equal(["tool-a", "tool-b"], turn.Effects.Select(e => e.Id));
        Assert.Equal("VisibleAll done", turn.Display.ToString());
        var assistant = Assistant(wire);
        var tools = assistant.GetProperty("tool_calls");
        Assert.Equal("private-message", assistant.GetProperty("extra_content").GetProperty("google").GetProperty("thought_signature").GetString());
        Assert.Equal("private-a", tools[0].GetProperty("extra_content").GetProperty("google").GetProperty("thought_signature").GetString());
        Assert.Equal("private-b", tools[1].GetProperty("extra_content").GetProperty("thought_signature").GetString());
        Assert.DoesNotContain("private", JsonSerializer.Serialize(turn.Rows));
        Assert.DoesNotContain("thought\"", assistant.GetRawText());
    }

    [Theory]
    [InlineData(Gemini, DeepSeek)]
    [InlineData(DeepSeek, Router)]
    [InlineData(Router, Gemini)]
    [InlineData(Router, Router)]
    [InlineData(Router, "https://unrelated.test/v1")]
    [InlineData("https://custom.test/v1", DeepSeek)]
    public async Task ChatFallbackCannotReceiveIssuerStateOrUnrelatedStoredReasoning(string source, string destination)
    {
        using var primary = new ProviderFixture();
        using var backup = new ProviderFixture();
        primary.AddJson(ChatReply(PrivateChatMessage()));
        primary.AddJson("{}", HttpStatusCode.BadGateway);
        backup.AddJson(Reply(Chat));
        const string model = "deepseek-gemini";
        var provider = new FallbackChatProvider(primary.Provider(Chat, source, model), model, [new(Chat, destination, model)],
            options => backup.Provider(options.Kind, options.BaseUrl, model), (_, _) => Task.FromResult(true));
        var turn = new Turn();
        await turn.Run(provider);
        Assert.Single(turn.Effects);
        Assert.Equal("VisibleAll done", turn.Display.ToString());
        var assistant = Assistant(backup, 0);
        Assert.DoesNotContain("private", assistant.GetRawText());
        Assert.Equal("tool-a", assistant.GetProperty("tool_calls")[0].GetProperty("id").GetString());
        if (destination is DeepSeek or Router)
            Assert.Equal(" ", assistant.GetProperty("reasoning_content").GetString());
        else
            Assert.False(assistant.TryGetProperty("reasoning_content", out _));
    }

    [Theory]
    [InlineData(Gemini)]
    [InlineData(Router)]
    [InlineData(DeepSeek)]
    public async Task OverlargePrivateChatStateCannotEscapeOrExecute(string endpoint)
    {
        using var wire = new ProviderFixture();
        wire.AddJson(ChatReply(PrivateChatMessage("private-" + new string('x', 530_000))));
        var turn = new Turn();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => turn.Run(wire.Provider(Chat, endpoint)));
        Assert.DoesNotContain("private-", error.ToString() + JsonSerializer.Serialize(turn.Rows) + turn.Display);
        Assert.Empty(turn.Effects);
        Assert.Single(wire.Requests);
    }
}
