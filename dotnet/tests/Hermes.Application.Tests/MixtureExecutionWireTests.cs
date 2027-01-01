using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Hermes.Core;
using Hermes.Runtime;

namespace Hermes.Application.Tests;

public sealed partial class MixtureExecutionTests
{
    [Fact]
    public async Task WireUsesReviewedUrlsKeysTextAndNoHiddenInstructionsAcrossAllThreeProtocols()
    {
        var captured = new ConcurrentDictionary<string, Sent>();
        using var client = new HttpClient(new MixtureTransport(captured));
        using var host = new AgentHost(_profile, options => new HttpChatProvider(client, options));
        host.ConfigureTemporary(host.Settings, Primary);
        var preset = host.Mixtures.Read()!;
        const string prompt = "  Two lines π\nsecond line  ";
        var result = Assert.IsType<MixtureResult>(
            await host.RunMixtureAsync(null, null, null, prompt, preset, Approve, Token));
        Assert.True(result.Committed, result.Notice);
        Assert.Equal("Combined", result.Answer);
        Assert.Equal(3, captured.Count);
        foreach (var route in preset.Routes())
        {
            var sent = captured[route.Model];
            var review = route == preset.Aggregator ? _reviews[1] : _reviews[0];
            Assert.Contains(sent.Endpoint.AbsoluteUri, review.Details);
            Assert.Equal(route.KeyVariable == _keyName ? "Bearer " + Secret : null, sent.Auth);
            Assert.False(sent.Payload.TryGetProperty("tools", out _));
            Assert.False(sent.Payload.TryGetProperty("metadata", out _));
            Assert.DoesNotContain("Hidden", sent.Payload.GetRawText());
            Assert.DoesNotContain(Primary, sent.Payload.GetRawText());
            Assert.DoesNotContain(Secret, sent.Payload.GetRawText());
        }
        var first = Assert.Single(captured["first"].Payload.GetProperty("messages").EnumerateArray());
        var second = Assert.Single(captured["second"].Payload.GetProperty("messages").EnumerateArray());
        Assert.False(captured["second"].Payload.TryGetProperty("system", out _));
        Assert.Equal(prompt, first.GetProperty("content").GetString());
        Assert.Equal(prompt, second.GetProperty("content")[0].GetProperty("text").GetString());
        var final = captured["combine"].Payload;
        Assert.False(final.GetProperty("store").GetBoolean());
        var input = final.GetProperty("input").EnumerateArray().ToArray();
        Assert.Equal(["system", "user"], input.Select(i => i.GetProperty("role").GetString()));
        foreach (var entry in input)
            Assert.Contains(entry.GetProperty("content").GetString()!, _reviews[1].Details);
        using var payload = JsonDocument.Parse(input[1].GetProperty("content").GetString()!);
        Assert.Equal(prompt, payload.RootElement.GetProperty("request").GetString());
        Assert.Equal(["A ***", "B"], payload.RootElement.GetProperty("references").EnumerateArray()
            .Select(r => r.GetProperty("text").GetString()));
        Assert.Equal(new TokenUsage(39, 15, 9), host.Store.Usage().Totals);
        Assert.Equal(3, host.Store.Usage().Requests);
        Assert.Equal(0, host.Store.Usage().UnknownUsageRequests);
        Assert.Equal([prompt, "Combined"], host.Store.Messages(result.SessionId).Select(r => r.Content));
    }

    private sealed record Sent(Uri Endpoint, string? Auth, JsonElement Payload);

    private sealed class MixtureTransport(ConcurrentDictionary<string, Sent> requests) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var body = document.RootElement;
            string model = body.GetProperty("model").GetString()!;
            var auth = request.Headers.TryGetValues("x-api-key", out var keys)
                ? keys.Single() : request.Headers.Authorization?.ToString();
            if (!requests.TryAdd(model, new(request.RequestUri!, auth, body.Clone())))
                throw new InvalidOperationException("Repeated request");
            var data = model switch
            {
                "first" =>
                    Frame("""{"choices":[{"index":0,"delta":{"content":"<thi"}}]}""") +
                    Frame("""{"choices":[{"index":0,"delta":{"content":"nk>Hidden</think>A private-advisor-token"},"finish_reason":"stop"}]}""") +
                    Frame("""{"choices":[],"usage":{"prompt_tokens":13,"completion_tokens":5,"cached_tokens":3}}""") + Frame("[DONE]"),
                "second" =>
                    Frame("""{"type":"message_start","message":{"usage":{"input_tokens":8,"cache_read_input_tokens":3,"cache_creation_input_tokens":2}}}""") +
                    Frame("""{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"B"}}""") +
                    Frame("""{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":5}}""") +
                    Frame("""{"type":"message_stop"}"""),
                "combine" =>
                    Frame("""{"type":"response.output_text.delta","output_index":0,"content_index":0,"delta":"Combined"}""") +
                    Frame("""{"type":"response.completed","response":{"status":"completed","usage":{"input_tokens":13,"output_tokens":5,"input_tokens_details":{"cached_tokens":3}}}}"""),
                _ => throw new InvalidOperationException("Unexpected provider")
            };
            return new(HttpStatusCode.OK) { Content = new StringContent(data, Encoding.UTF8, "text/event-stream") };
        }

        private static string Frame(string json) => "data: " + json + "\n\n";
    }

    [Theory]
    [InlineData("bad\rmodel")]
    [InlineData("private-ordinary-key")]
    [InlineData("private-advisor-token")]
    [InlineData("invisible\u202Evalue")]
    public async Task UnsafeOrdinaryModelCannotEnterTheSessionRecord(string model)
    {
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            _host.RunMixtureAsync(null, null, model, "prompt", _preset, Approve, Token));
        Assert.Empty(_reviews);
        Assert.Empty(_requests);
        Assert.Empty(_host.Store.List());
    }

    [Fact]
    public async Task RejectsCarriageReturnsThatCouldObscureTheReview()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => RunAsync(prompt: "not visible\roverwrite"));
        Assert.Empty(_reviews);
        Assert.Empty(_requests);
    }
}
