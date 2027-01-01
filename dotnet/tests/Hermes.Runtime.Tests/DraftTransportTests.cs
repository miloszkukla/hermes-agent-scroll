using System.Net;
using System.Text;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Runtime.Tests;

public sealed partial class DraftTransportTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Contract = """{"outcome":"Prêt","verification":"Check","constraints":"","boundaries":"","stop_when":""}""";
    private const string Private = "private-fixture-data";
    private static readonly TokenUsage Charge = new(12, 4, 3) { Tier = new("normal", null) };
    private static readonly TokenUsage Unknown = new(0, 0) { Tier = new("normal", null, true) };
    private static readonly object Counters = new { input_tokens = 12, output_tokens = 4, cached_tokens = 3 };
    private static readonly object ChatCounters = new
    {
        prompt_tokens = 12, completion_tokens = 4, total_tokens = 16, prompt_tokens_details = new { cached_tokens = 3 }
    };
    private static readonly object AnthropicCounters = new
    {
        input_tokens = 7, output_tokens = 4, cache_creation_input_tokens = 2, cache_read_input_tokens = 3
    };

    private static ProviderOptions Options(ProviderKind kind) =>
        new(kind, "https://fixture.invalid/v1", "reviewed-model", "reviewed-key", 2048) { AllowRequestRetries = false };

    private static async Task<string> SendAsync(HttpMessageHandler handler, ProviderKind kind, Action<TokenUsage> report,
        ProviderOptions? options = null, CancellationToken? token = null)
    {
        using var http = new HttpClient(handler, disposeHandler: false);
        var provider = new HttpChatProvider(http, options ?? Options(kind));
        return await provider.CompleteDraftAsync(ProviderFixture.Prompt, report, token ?? Token);
    }

    private static string Json(object value) => JsonSerializer.Serialize(value);
    private static string Event(object frame, string? type = null) =>
        (type == null ? "" : "event: " + type + "\r\n") + "data: " + Json(frame) + "\r\n\r\n";
    private const string Done = "data: [DONE]\n\n";
    private static object Part(string text) => new { type = "output_text", text, annotations = Array.Empty<object>() };
    private static object Message(string text) => new
    {
        type = "message", id = "m", role = "assistant", phase = "final_answer",
        status = "completed", content = new[] { Part(text) }
    };

    private static object Snapshot(string text, object? usage) => new
    {
        id = "r", status = "completed", output = new[] { Message(text) }, usage, reasoning = new { effort = (string?)null }
    };

    private static string Standalone(ProviderKind kind) => kind switch
    {
        ProviderKind.ChatCompletions => Json(new
        {
            choices = new[] { new { finish_reason = "stop", message = new { role = "assistant", content = Contract } } },
            usage = ChatCounters
        }),
        ProviderKind.Responses => Json(Snapshot(Contract, Counters)),
        _ => Json(new
        {
            type = "message", role = "assistant", stop_reason = "end_turn", usage = AnthropicCounters,
            content = new[] { new { type = "text", text = Contract } }
        })
    };

    private static string Chunk(string text) =>
        Event(new { id = "c", choices = new[] { new { index = 0, delta = new { role = "assistant", content = text } } } });

    private static string Stop(string reason = "stop") =>
        Event(new { id = "c", choices = new[] { new { index = 0, delta = new { }, finish_reason = reason } } });

    private static string Billing(object usage) => Event(new { id = "c", choices = Array.Empty<object>(), usage });
    private static string Completed(string text) =>
        Event(new { type = "response.completed", response = Snapshot(text, Counters) }, "response.completed");

    private static string Streamed(ProviderKind kind) => kind switch
    {
        ProviderKind.ChatCompletions => Chunk(Contract[..9]) + Chunk(Contract[9..]) + Stop() + Billing(ChatCounters) + Done,
        ProviderKind.Responses =>
            Event(new { type = "response.created", response = new { id = "r", status = "in_progress" } }) +
            Event(new { type = "response.output_item.added", output_index = 0, item = new
                { type = "message", role = "assistant", id = "m", status = "in_progress", content = Array.Empty<object>() } }) +
            Event(new { type = "response.content_part.added", content_index = 0, item_id = "m", part = Part("") }) +
            Event(new { type = "response.output_text.delta", item_id = "m", delta = Contract }) +
            Event(new { type = "response.output_text.done", item_id = "m", text = Contract }) +
            Event(new { type = "response.content_part.done", item_id = "m", part = Part(Contract) }) +
            Event(new { type = "response.output_item.done", output_index = 0, item = Message(Contract) }) +
            Completed(Contract),
        _ =>
            Event(new { type = "message_start", message = new
            {
                type = "message", id = "a", role = "assistant", content = Array.Empty<object>(),
                usage = new { input_tokens = 7, output_tokens = 1, cache_creation_input_tokens = 2, cache_read_input_tokens = 3 }
            } }, "message_start") + Event(new { type = "ping" }) +
            Event(new { type = "content_block_start", index = 0, content_block = new { type = "text", text = "" } }) +
            Event(new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text = Contract } }) +
            Event(new { type = "content_block_stop", index = 0 }) +
            Event(new { type = "message_delta", delta = new { stop_reason = "end_turn" }, usage = new { output_tokens = 4 } }) +
            Event(new { type = "message_stop" }, "message_stop")
    };

    [Theory]
    [InlineData(ProviderKind.ChatCompletions, true)]
    [InlineData(ProviderKind.ChatCompletions, false)]
    [InlineData(ProviderKind.Responses, true)]
    [InlineData(ProviderKind.Responses, false)]
    [InlineData(ProviderKind.Anthropic, true)]
    [InlineData(ProviderKind.Anthropic, false)]
    public async Task SingleToolFreeRequestWithOneTerminalCharge(ProviderKind kind, bool stream)
    {
        using var fixture = new ProviderFixture();
        if (stream) fixture.AddStream(Streamed(kind).Replace("\\u00EA", "ê", StringComparison.Ordinal));
        else fixture.AddJson(Standalone(kind));
        int admission = 0;
        var options = Options(kind) with
        {
            BeforeRequestAsync = _ =>
            {
                Assert.Empty(fixture.Requests);
                admission++;
                return Task.CompletedTask;
            }
        };
        List<TokenUsage> usages = [];
        Assert.Equal(Contract, await SendAsync(fixture, kind, usages.Add, options));
        Assert.Equal(1, admission);
        Assert.Equal(Charge, Assert.Single(usages));
        var request = Assert.Single(fixture.Requests);
        var body = request.Body;
        Assert.Equal("reviewed-model", body.GetProperty("model").GetString());
        Assert.True(body.GetProperty("stream").GetBoolean());
        foreach (var key in new[] { "tools", "reasoning", "reasoning_effort", "thinking", "service_tier", "speed", "include" })
            Assert.False(body.TryGetProperty(key, out _));
        Assert.Contains("question", body.GetRawText());
        Assert.Contains("fixed", body.GetRawText());
        Assert.DoesNotContain("reviewed-key", body.GetRawText());
        Assert.False(request.Headers.Contains("anthropic-beta"));
    }

    [Theory]
    [InlineData("history")]
    [InlineData("tool")]
    [InlineData("reasoning")]
    [InlineData("media")]
    [InlineData("retries")]
    [InlineData("effort")]
    [InlineData("tier")]
    [InlineData("limit")]
    [InlineData("approval")]
    public async Task InvalidOrWithdrawnRequestCannotDispatch(string issue)
    {
        using var fixture = new ProviderFixture();
        using var http = new HttpClient(fixture, false);
        var options = Options(ProviderKind.ChatCompletions) with
        {
            AllowRequestRetries = issue == "retries",
            ReasoningEffort = issue == "effort" ? "high" : null,
            FastWindow = issue == "tier" ? new(FastMode.Normal, false) : null,
            MaxOutputTokens = issue == "limit" ? 2049 : 1024,
            BeforeRequestAsync = _ => issue == "approval" ? throw new InvalidOperationException(Private) : Task.CompletedTask
        };
        var provider = new HttpChatProvider(http, options);
        var input = issue switch
        {
            "history" => [.. ProviderFixture.Prompt, new ChatMessage("assistant", Private)],
            "tool" => [new ChatMessage("system", "fixed"), new("user", "question", [new("id", "name", Private)])],
            "reasoning" => [new ChatMessage("system", "fixed"), new("user", "question", Reasoning: Private)],
            "media" => [new ChatMessage("system", "fixed"), new("user", "question", Attachments: [new("a", "text/plain", "QQ==")])],
            _ => ProviderFixture.Prompt
        };
        List<TokenUsage> usages = [];
        var failure = await Record.ExceptionAsync(() => provider.CompleteDraftAsync(input, usages.Add, Token));
        Assert.NotNull(failure);
        Assert.DoesNotContain(Private, failure.ToString());
        Assert.Empty(usages);
        Assert.Empty(fixture.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task ErrorBodySettlesWithoutReplayOrRawDetails(HttpStatusCode status)
    {
        using var fixture = new ProviderFixture();
        var error = Json(new { error = new { message = "stream_options unsupported " + Private, usage = ChatCounters } });
        using var reply = new HttpResponseMessage(status) { Content = new StringContent(error, Encoding.UTF8, "application/json") };
        reply.Headers.Add("Retry-After", "0");
        fixture.Add(reply);
        fixture.AddJson(Standalone(ProviderKind.ChatCompletions));
        await Refused(fixture, ProviderKind.ChatCompletions, Charge);
    }

    private static async Task Refused(ProviderFixture fixture, ProviderKind kind, TokenUsage expected)
    {
        List<TokenUsage> usages = [];
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => SendAsync(fixture, kind, usages.Add));
        Assert.DoesNotContain(Private, error.ToString());
        Assert.DoesNotContain("reviewed-key", error.ToString());
        Assert.Null(error.InnerException);
        Assert.Single(fixture.Requests);
        Assert.Equal(expected, Assert.Single(usages));
    }
}
