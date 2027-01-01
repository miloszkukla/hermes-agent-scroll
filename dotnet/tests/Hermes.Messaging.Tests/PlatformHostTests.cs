using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using static Hermes.Messaging.Tests.Fixture;

namespace Hermes.Messaging.Tests;

public sealed class PlatformHostTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("HermesPlatforms-");
    private string Database => Path.Combine(_home.FullName, "messaging.db");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task ReconnectOnlyGatesTheNextAttemptAndNeverReplaysAnUnconfirmedDelivery()
    {
        using var ledger = new MessageLedger(Database);
        using var handler = new Poller();
        using var http = new HttpClient(handler);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var logs = new ConcurrentQueue<string>();
        var ready = Signal();
        var controls = new PlatformControls(Database, () => []);
        int prompts = 0;
        var run = MessagingHost.RunConfiguredAsync([Settings("telegram", "12")], ledger, http,
            (_, _) => Task.FromResult("synthetic"), async (_, _, token) =>
            {
                Interlocked.Increment(ref prompts);
                handler.Started.TrySetResult();
                await handler.Release.Task.WaitAsync(token);
                return "response";
            }, stop.Token, text =>
            {
                logs.Enqueue(text);
                if (!text.Contains("Retrying")) return;
                var row = Assert.Single(controls.Read(Token).Platforms);
                controls.Apply(row, true, Token);
                ready.TrySetResult();
            });
        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            var held = Assert.Single(controls.Read(Token).Platforms);
            Assert.True(held.CanResume);
            handler.Release.TrySetResult();
            await handler.Delivered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.Equal(2, handler.Polls);
            Assert.Equal(1, prompts);
            Assert.True(Assert.Single(controls.Read(Token).Platforms).CanResume);
            controls.Apply(held, false, Token);
            await Task.WhenAll(handler.Reconnected.Task, handler.LastReply.Task).WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.Equal("connected", Assert.Single(controls.Read(Token).Platforms).State);
        }
        finally { await stop.CancelAsync(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(1, prompts);
        Assert.Equal(5, handler.Sent.Count);
        Assert.Equal("response", handler.Sent.First());
        Assert.All(handler.Sent.Skip(1), reply =>
            Assert.Equal("Messaging reconnect controls are available only to the local operator.", reply));
        Assert.Contains(logs, entry => entry.Contains("Skipping automatic resend"));
        Assert.All(logs, entry =>
        {
            Assert.DoesNotContain("private", entry);
            Assert.DoesNotContain("500:example", entry);
        });
    }

    [Fact]
    public async Task ConfigurationFailureStopsOnlyThatAdapterAndDrainsItsExistingTurn()
    {
        using var ledger = new MessageLedger(Database);
        using var handler = new Poller(terminal: true);
        using var http = new HttpClient(handler);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var controls = new PlatformControls(Database, () => []);
        var failed = Signal();
        var retrying = Signal();
        var run = MessagingHost.RunConfiguredAsync([Settings("slack", "U012345"), Settings("telegram", "12")], ledger, http,
            (_, _) => Task.FromResult("synthetic"), async (_, _, token) =>
            {
                handler.Started.TrySetResult();
                await handler.Release.Task.WaitAsync(token);
                return "response";
            }, stop.Token, text =>
            {
                if (text.Contains("slack disconnected"))
                {
                    var slack = controls.Read(Token).Platforms.Single(p => p.Name == "slack");
                    controls.Apply(slack, true, Token);
                    retrying.TrySetResult();
                }
                if (text.Contains("telegram stopped")) failed.TrySetResult();
            });

        try
        {
            await Task.WhenAll(retrying.Task, failed.Task).WaitAsync(TimeSpan.FromSeconds(10), Token);
            var snapshot = controls.Read(Token);
            var paused = snapshot.Platforms.Single(p => p.Name == "slack");
            var terminal = snapshot.Platforms.Single(p => p.Name == "telegram");
            Assert.True(paused.CanResume);
            Assert.Equal("failed", terminal.State);
            Assert.Throws<InvalidOperationException>(() => controls.Apply(terminal, false, Token));
            handler.Release.TrySetResult();
            await handler.Delivered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.Equal(["response"], handler.Sent);
            Assert.False(run.IsCompleted);
            Assert.Equal(1, handler.Identities);
            controls.Apply(paused, false, Token);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => run.WaitAsync(TimeSpan.FromSeconds(10), Token));
            Assert.Contains("credentials", error.Message);
            Assert.DoesNotContain("private", error.Message);
            Assert.Equal(2, handler.Identities);
            Assert.False(controls.Read(Token).Running);
            Assert.Throws<InvalidOperationException>(() => controls.Apply(paused, false, Token));
        }
        finally { await stop.CancelAsync(); }
    }

    private sealed class Poller(bool terminal = false) : HttpMessageHandler
    {
        internal readonly TaskCompletionSource Started = Signal(), Release = Signal(), Delivered = Signal(),
            Reconnected = Signal(), LastReply = Signal();
        internal readonly ConcurrentQueue<string> Sent = new();
        internal int Polls, Identities;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var method = request.RequestUri!.Segments[^1];
            switch (method)
            {
                case "auth.test":
                    if (Interlocked.Increment(ref Identities) == 1) throw new HttpRequestException("private endpoint");
                    return new(HttpStatusCode.Forbidden);
                case "getMe":
                    return Ok(TelegramIdentity);
                case "getUpdates":
                    switch (Interlocked.Increment(ref Polls))
                    {
                        case 1:
                            return terminal ? Updates("private prompt") :
                                Updates("private prompt", "/platforms list", "!platform pause telegram", "/gateway resume telegram");
                        case 2:
                            await Started.Task.WaitAsync(token);
                            if (terminal) return new(HttpStatusCode.Unauthorized);
                            throw new HttpRequestException("private endpoint");
                        case 3:
                            return Updates("private prompt", "/platforms list", "!platform pause telegram",
                                "/gateway resume telegram", "/platforms@ExampleBot pause telegram");
                        default:
                            Reconnected.TrySetResult();
                            await Task.Delay(Timeout.Infinite, token);
                            throw new InvalidOperationException();
                    }
                case "sendMessage":
                    var body = JsonElement.Parse(await request.Content!.ReadAsStringAsync(token));
                    Sent.Enqueue(body.GetProperty("text").GetString()!);
                    if (terminal || Sent.Count == 4) Delivered.TrySetResult();
                    if (!terminal && Sent.Count == 1) throw new HttpRequestException("private endpoint");
                    if (Sent.Count == 5) LastReply.TrySetResult();
                    return Ok(Success);
                default:
                    throw new InvalidOperationException("Unexpected fake transport request.");
            }
        }

        private static HttpResponseMessage Ok(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };

        private static HttpResponseMessage Updates(params string[] messages) => Ok(JsonSerializer.Serialize(new
        {
            ok = true,
            result = messages.Select((text, index) => new
            {
                update_id = index + 1,
                message = new
                {
                    message_id = index + 1, @from = new { id = 12, is_bot = false }, chat = new { id = 12, type = "private" }, text
                }
            })
        }));
    }

    public void Dispose() => _home.Delete(true);
}
