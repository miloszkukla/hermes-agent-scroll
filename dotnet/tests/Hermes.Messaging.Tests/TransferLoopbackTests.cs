using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Hermes.Messaging.Tests;

public sealed partial class TransferTests
{
    // Keep the production Telegram endpoint fixed. Only this fixture substitutes IPv4 loopback.
    private sealed class Loopback(int port) : DelegatingHandler(new SocketsHttpHandler
        { AllowAutoRedirect = false, UseProxy = false })
    {
        private int _polls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string operation = request.RequestUri?.AbsoluteUri switch
            {
                "https://api.telegram.org/bot500:synthetic/getMe" => "getMe",
                "https://api.telegram.org/bot500:synthetic/getUpdates" => "getUpdates",
                "https://api.telegram.org/bot500:synthetic/sendMessage" => "sendMessage",
                _ => throw new InvalidOperationException("Unexpected API.")
            };
            if (operation == "getUpdates" && Interlocked.Increment(ref _polls) > 1)
                await Task.Delay(Timeout.Infinite, token);
            request.RequestUri = new Uri($"http://127.0.0.1:{port}/{operation}");
            using var content = request.Content!;
            request.Content = new ByteArrayContent(await content.ReadAsByteArrayAsync(token));
            return await base.SendAsync(request, token);
        }
    }

    private static async Task<JsonElement> Exchange(TcpListener server, string operation, object response, CancellationToken token)
    {
        using var connection = await server.AcceptTcpClientAsync(token);
        await using var stream = connection.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        Assert.Equal($"POST /{operation} HTTP/1.1", await reader.ReadLineAsync(token));
        int length = -1;
        while (await reader.ReadLineAsync(token) is { Length: > 0 } header)
            if (header.StartsWith("Content-Length: ", StringComparison.OrdinalIgnoreCase))
                length = int.Parse(header[16..], System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(length, 2, 8192);
        char[] body = new char[length];
        Assert.Equal(length, await reader.ReadBlockAsync(body, token));
        var json = JsonSerializer.Serialize(response);
        var payload = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n" +
            $"Content-Length: {json.Length}\r\nConnection: close\r\n\r\n{json}");
        await stream.WriteAsync(payload, token);
        return JsonElement.Parse(new string(body));
    }

    [Fact]
    public async Task LoopbackPollingAndDeliveryDeduplicateOneReviewedPullOnTheOriginalTopic()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var client = new HttpClient(new Loopback(((IPEndPoint)server.LocalEndpoint).Port));
        using var ledger = new MessageLedger(Database);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        stop.CancelAfter(TimeSpan.FromSeconds(30));
        int calls = 0;
        var task = MessagingHost.RunConfiguredAsync(AdapterSettings.Load(Read), ledger, client,
            (_, _) => throw new InvalidOperationException(), (_, _, _) => throw new InvalidOperationException(), stop.Token,
            transfer: (request, _) =>
            {
                Interlocked.Increment(ref calls);
                request.TryDisclose(Note);
                return Task.FromResult<MessagingControlResult?>(null);
            });
        try
        {
            await Exchange(server, "getMe", new { ok = true, result = new { id = 500, is_bot = true } }, stop.Token);
            var update = Envelope(7, "/handoff pull", 5);
            await Exchange(server, "getUpdates", new { ok = true,
                result = new[] { update, update, Envelope(8, "/topic", 5) } }, stop.Token);
            var reply = new { ok = true, result = new { message_id = 99, chat = new { id = 12, type = "private" },
                is_topic_message = true, message_thread_id = 5 } };
            var note = await Exchange(server, "sendMessage", reply, stop.Token);
            var status = await Exchange(server, "sendMessage", reply, stop.Token);
            Assert.Equal(1, calls);
            Assert.Equal(Note, note.Text("text"));
            Assert.Equal(12, note.Number("chat_id"));
            Assert.Equal(5, note.Number("message_thread_id"));
            Assert.True(note.True("protect_content"));
            Assert.True(note.Field("link_preview_options").True("is_disabled"));
            Assert.Contains("separate private topic", status.Text("text"));
            Assert.DoesNotContain(Note, status.Text("text"));
        }
        finally
        {
            await stop.CancelAsync();
            try { await task.WaitAsync(TimeSpan.FromSeconds(15), Token); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }
}
