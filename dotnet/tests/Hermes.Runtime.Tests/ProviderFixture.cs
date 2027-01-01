using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Runtime.Tests;

internal sealed class ProviderFixture : HttpMessageHandler
{
    internal static readonly ChatMessage[] Prompt = [new("system", "fixed"), new("user", "question")];
    internal static readonly ToolDefinition[] Tools = [new("read_file", "Read", """{"type":"object","properties":{"name":{"type":"string"}}}""")];

    private readonly Queue<HttpResponseMessage> _responses = new();
    public List<(Uri Url, HttpRequestHeaders Headers, JsonElement Body)> Requests { get; } = [];

    public void Add(HttpResponseMessage response) => _responses.Enqueue(response);

    public void AddJson(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        Add(new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });

    public void AddStream(string body)
    {
        var stream = new StreamContent(new ByteStream(Encoding.UTF8.GetBytes(body)));
        stream.Headers.ContentType = new("text/event-stream");
        Add(new(HttpStatusCode.OK) { Content = stream });
    }

    public HttpChatProvider Provider(ProviderKind kind, string url = "https://example.test/api/v1",
        string model = "test", string? effort = null) =>
        new(new HttpClient(this, disposeHandler: false), new(kind, url, model, "test-secret", ReasoningEffort: effort));

    public static string Reply(ProviderKind kind) => kind switch
    {
        ProviderKind.ChatCompletions => """{"choices":[{"message":{"content":"All done"},"finish_reason":"stop"}]}""",
        ProviderKind.Responses => """{"status":"completed","output":[{"type":"message","content":[{"type":"output_text","text":"All done"}]}]}""",
        ProviderKind.Anthropic => """{"type":"message","content":[{"type":"text","text":"All done"}],"stop_reason":"end_turn"}""",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        JsonElement body = request.Content == null ? default :
            JsonSerializer.Deserialize<JsonElement>(await request.Content.ReadAsByteArrayAsync(cancellationToken));
        Requests.Add((request.RequestUri!, request.Headers, body));
        return _responses.Dequeue();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            while (_responses.TryDequeue(out var response))
                response.Dispose();
        base.Dispose(disposing);
    }

    // One byte at a time forces the actual framework parser to handle fragmented UTF-8 and frame boundaries.
    private sealed class ByteStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(1, buffer.Length)], cancellationToken);
    }
}
