using System.Net;
using System.Net.Sockets;
using System.Text;
using Hermes.Core;
using static Hermes.Runtime.Tests.ProviderFixture;

namespace Hermes.Runtime.Tests;

public sealed class HttpTransportTests
{
    [Fact]
    public async Task ReachesTheUiBeforeSocketCloseAndCancelsAnIdleStream()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var turn = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var client = HttpChatProvider.CreateClient();
        var provider = new HttpChatProvider(client, new(ProviderKind.ChatCompletions, $"http://{server.LocalEndpoint}/v1", "m"));
        var shown = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var saved = new List<ChatMessage>();

        var pending = new AgentLoop(provider).RunAsync(Prompt, [], (_, _) => throw new InvalidOperationException(),
            row => { saved.Add(row); return Task.CompletedTask; }, value => shown.TrySetResult(value),
            cancellationToken: turn.Token);

        using var peer = await server.AcceptTcpClientAsync(deadline.Token);
        using var stream = peer.GetStream();
        string request = await ReadRequestAsync(stream, deadline.Token);
        Assert.StartsWith("POST /v1/chat/completions HTTP/1.1", request);
        Assert.DoesNotContain("Authorization:", request, StringComparison.OrdinalIgnoreCase);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(
            "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"partial ✓\"}}]}\n\n"), deadline.Token);

        Assert.Equal("partial ✓", await shown.Task.WaitAsync(deadline.Token));
        Assert.False(pending.IsCompleted);
        turn.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(deadline.Token));
        Assert.Equal(new("assistant", "partial ✓", IsError: true), Assert.Single(saved));
    }

    [Fact]
    public async Task RedirectsCannotForwardAnthropicKeys()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var client = HttpChatProvider.CreateClient();
        var provider = new HttpChatProvider(client, new(ProviderKind.Anthropic, $"http://{server.LocalEndpoint}", "m", "fixture-key"));
        var pending = provider.SummarizeAsync("hello", deadline.Token);

        using var peer = await server.AcceptTcpClientAsync(deadline.Token);
        using var stream = peer.GetStream();
        string request = await ReadRequestAsync(stream, deadline.Token);
        Assert.Contains("x-api-key: fixture-key", request, StringComparison.OrdinalIgnoreCase);
        await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 307 Temporary Redirect\r\n" +
            $"Location: http://{server.LocalEndpoint}/receiver\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), deadline.Token);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => pending.WaitAsync(deadline.Token));
        Assert.Equal(HttpStatusCode.TemporaryRedirect, error.StatusCode);
        Assert.False(server.Pending());
    }

    // Only the fixture's ASCII request body is read here. Drain it before responding to support keep-alive clients.
    internal static async Task<string> ReadRequestAsync(NetworkStream stream, CancellationToken token)
    {
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        var headers = new StringBuilder();
        int length = 0;
        while (await reader.ReadLineAsync(token) is { Length: > 0 } line)
        {
            headers.AppendLine(line);
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                length = int.Parse(line.AsSpan("Content-Length:".Length));
        }
        var body = new char[length];
        await reader.ReadBlockAsync(body, token);
        return headers.ToString();
    }
}
