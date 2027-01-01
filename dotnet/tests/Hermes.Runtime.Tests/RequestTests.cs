using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Hermes.Core;
using static Hermes.Runtime.Tests.ProviderFixture;

namespace Hermes.Runtime.Tests;

public sealed class RequestTests
{
    private static readonly ChatAttachment Text = new("note.md", "text/markdown; charset=UTF-8",
        Convert.ToBase64String(Encoding.UTF8.GetBytes("Zażółć gęślą jaźń")));
    private static readonly ChatAttachment Image = new("image.png", "image/png", "iVBORw0KGgo=");

    [Theory]
    [InlineData(ProviderKind.ChatCompletions)]
    [InlineData(ProviderKind.Anthropic)]
    [InlineData(ProviderKind.Responses)]
    public async Task PersistsToolsAndProjectsAttachmentsUsingTheProviderProtocol(ProviderKind kind)
    {
        using var wire = new ProviderFixture();
        wire.AddJson(kind switch
        {
            ProviderKind.ChatCompletions => """
                {"choices":[{"message":{"tool_calls":[{"id":"a","function":{"name":"read_file","arguments":"{}"}},{"id":"b","function":{"name":"read_file","arguments":"{\"name\":\"two\"}"}}]}}]}
                """,
            ProviderKind.Anthropic => """
                {"type":"message","content":[{"type":"tool_use","id":"a","name":"read_file","input":{}},{"type":"tool_use","id":"b","name":"read_file","input":{"name":"two"}}],"stop_reason":"tool_use"}
                """,
            _ => """
                {"status":"completed","output":[{"type":"function_call","call_id":"a","name":"read_file","arguments":"{}"},{"type":"function_call","call_id":"b","name":"read_file","arguments":"{\"name\":\"two\"}"}]}
                """
        });
        wire.AddJson(Reply(kind));
        var stored = new List<ChatMessage>();
        var published = new List<ChatMessage>();
        var requests = new List<IReadOnlyList<ChatMessage>>();
        ChatMessage[] prompt = [Prompt[0], Prompt[1] with { Attachments = [Text, Image] }];

        var answer = await new AgentLoop(wire.Provider(kind)).RunAsync(prompt, Tools,
            (call, _) => Task.FromResult(call.Id == "a"
                ? new ToolResult("screenshot", Attachments: [Image])
                : new ToolResult("file", Attachments: [Text])),
            row => { published.Add(row); return Task.CompletedTask; }, _ => { },
            (rows, _) => { requests.Add(rows); return Task.FromResult(rows); },
            cancellationToken: TestContext.Current.CancellationToken,
            commit: row =>
            {
                var assigned = row with { Sequence = stored.Count + 3, Timestamp = DateTimeOffset.UtcNow };
                stored.Add(assigned);
                return Task.FromResult(assigned);
            });

        Assert.Equal("All done", answer.Content);
        Assert.Equal(6, answer.Sequence);
        Assert.Equal([3L, 4L, 5L, 6L], published.Select(r => r.Sequence));
        Assert.Equal(stored, published);
        Assert.Equal([3L, 4L, 5L], requests[1].Skip(2).Select(r => r.Sequence));
        Assert.Equal(Image, Assert.Single(stored[1].Attachments!));
        Assert.Equal(Text, Assert.Single(stored[2].Attachments!));
        Assert.Equal(2, wire.Requests.Count);
        var body = wire.Requests[1].Body;
        switch (kind)
        {
            case ProviderKind.ChatCompletions:
                var chat = body.GetProperty("messages");
                Assert.Equal(["system", "user", "assistant", "tool", "tool", "user"],
                    chat.EnumerateArray().Select(m => m.GetProperty("role").GetString()));
                Assert.Contains("Zażółć", chat[1].GetProperty("content")[0].GetProperty("text").GetString());
                Assert.Equal("a", chat[3].GetProperty("tool_call_id").GetString());
                Assert.Equal("b", chat[4].GetProperty("tool_call_id").GetString());
                Assert.Contains("Zażółć", chat[4].GetProperty("content").GetString());
                AssertChatImage(chat[1].GetProperty("content")[1]);
                AssertChatImage(chat[5].GetProperty("content")[1]);
                break;
            case ProviderKind.Anthropic:
                var messages = body.GetProperty("messages");
                Assert.Equal(3, messages.GetArrayLength());
                Assert.Contains("Zażółć", messages[0].GetProperty("content")[0].GetProperty("text").GetString());
                AssertAnthropicImage(messages[0].GetProperty("content")[1]);
                var results = messages[2].GetProperty("content");
                Assert.Equal("tool_result", results[0].GetProperty("type").GetString());
                Assert.Equal("a", results[0].GetProperty("tool_use_id").GetString());
                AssertAnthropicImage(results[0].GetProperty("content")[1]);
                Assert.Contains("Zażółć", results[1].GetProperty("content").GetString());
                break;
            case ProviderKind.Responses:
                var input = body.GetProperty("input");
                Assert.Equal(6, input.GetArrayLength());
                Assert.Contains("Zażółć", input[1].GetProperty("content")[0].GetProperty("text").GetString());
                AssertResponsesImage(input[1].GetProperty("content")[1]);
                Assert.Equal("function_call", input[2].GetProperty("type").GetString());
                Assert.Equal("function_call_output", input[4].GetProperty("type").GetString());
                Assert.Equal("a", input[4].GetProperty("call_id").GetString());
                AssertResponsesImage(input[4].GetProperty("output")[1]);
                Assert.Contains("Zażółć", input[5].GetProperty("output").GetString());
                break;
        }
    }

    private static void AssertChatImage(JsonElement image)
    {
        Assert.Equal("image_url", image.GetProperty("type").GetString());
        Assert.Equal("data:image/png;base64," + Image.DataBase64, image.GetProperty("image_url").GetProperty("url").GetString());
    }

    private static void AssertResponsesImage(JsonElement image)
    {
        Assert.Equal("input_image", image.GetProperty("type").GetString());
        Assert.Equal("data:image/png;base64," + Image.DataBase64, image.GetProperty("image_url").GetString());
    }

    private static void AssertAnthropicImage(JsonElement image)
    {
        Assert.Equal("image", image.GetProperty("type").GetString());
        var source = image.GetProperty("source");
        Assert.Equal("image/png", source.GetProperty("media_type").GetString());
        Assert.Equal(Image.DataBase64, source.GetProperty("data").GetString());
    }

    [Fact]
    public async Task InterruptedToolHistoriesAreClosedWithoutChangingTheOriginalRows()
    {
        using var wire = new ProviderFixture();
        wire.AddJson(Reply(ProviderKind.ChatCompletions));
        ChatMessage[] rows =
        [
            .. Prompt, new("assistant", "", [new("keep", "read_file", "{}"), new("lost", "read_file", "{}")]),
            new("tool", "first", ToolCallId: "keep"), new("user", "reopened"), new("user", "retry")
        ];
        await wire.Provider(ProviderKind.ChatCompletions)
            .CompleteAsync(rows, Tools, _ => { }, cancellationToken: TestContext.Current.CancellationToken);
        var chat = Assert.Single(wire.Requests).Body.GetProperty("messages");
        Assert.Equal("lost", chat[4].GetProperty("tool_call_id").GetString());
        Assert.Contains("outcome is unknown", chat[4].GetProperty("content").GetString());
        Assert.Equal("reopened\n\nretry", chat[5].GetProperty("content").GetString());
        Assert.Equal("reopened", rows[4].Content);
        Assert.Equal("retry", rows[5].Content);
    }

    [Fact]
    public async Task ListsAllAnthropicPagesAndStripsTheFullMethodName()
    {
        using var wire = new ProviderFixture();
        wire.AddJson("""{"data":[{"id":"Sonnet"}],"has_more":true,"last_id":"s+1"}""");
        wire.AddJson("""{"data":[{"id":"Sonnet"},{"id":"Haiku"}],"has_more":false}""");
        var models = await wire.Provider(ProviderKind.Anthropic, "https://example.test/v1/messages")
            .ListModelsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(["Haiku", "Sonnet"], models);
        Assert.Equal("/v1/models", wire.Requests[0].Url.AbsolutePath);
        Assert.Equal("?after_id=s%2B1", wire.Requests[1].Url.Query);
    }

    [Fact]
    public async Task RetriesOneShortRateLimitBeforeDelivery()
    {
        using var wire = new ProviderFixture();
        wire.Add(new(HttpStatusCode.TooManyRequests)
        {
            Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero) }
        });
        wire.AddJson(Reply(ProviderKind.Responses));
        string result = await wire.Provider(ProviderKind.Responses).SummarizeAsync("summarize", TestContext.Current.CancellationToken);
        Assert.Equal("All done", result);
        Assert.Equal(2, wire.Requests.Count);
        Assert.Equal(wire.Requests[0].Body.GetRawText(), wire.Requests[1].Body.GetRawText());
    }

    [Fact]
    public async Task DoesNotEchoSecretsInHttpErrorsOrOptions()
    {
        using var wire = new ProviderFixture();
        wire.AddJson("""{"error":{"message":"test-secret"}}""", HttpStatusCode.Unauthorized);
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            wire.Provider(ProviderKind.ChatCompletions).SummarizeAsync("summarize", TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);
        Assert.DoesNotContain("test-secret", ex.ToString());
        var options = new ProviderOptions(ProviderKind.Responses, "https://example.test", "model", "test-secret");
        Assert.DoesNotContain("test-secret", options.ToString());
    }

    [Theory]
    [InlineData("http://nonlocal.example")]
    [InlineData("https://user:pass@example.test/v1")]
    [InlineData("file:///no")]
    [InlineData("https://example.test/v1#fragment")]
    public void RefusesInvalidOrUnsafeCredentialRoutes(string address)
    {
        using var wire = new ProviderFixture();
        Assert.Throws<ArgumentException>(() => wire.Provider(ProviderKind.Anthropic, address));
        Assert.Empty(wire.Requests);
    }

    [Fact]
    public async Task PreCancelledTurnDoesNotSendAnyRequest()
    {
        using var wire = new ProviderFixture();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            wire.Provider(ProviderKind.ChatCompletions).SummarizeAsync("summarize", new(true)));
        Assert.Empty(wire.Requests);
    }
}
