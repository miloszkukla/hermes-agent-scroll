using Avalonia.Headless.XUnit;
using Hermes.Gateway;
using Hermes.Gateway.Tests;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task GatewayHistoryWindowMountsBeforeLiveEventsAndDoesNotInterruptAReplyOnBackfill()
    {
        await using var server = await TestGateway.StartAsync();
        await WithWindowAsync(async (window, _) =>
        {
            var client = new GatewayClient();
            var connection = client.ConnectAsync(server.Endpoint, "paging", Token);
            var peer = await server.HandshakeAsync("paging", transcriptPaging: true);
            await connection;
            async Task RefreshAsync()
            {
                foreach (var _ in Enumerable.Range(0, 2))
                    await peer.ResultAsync(await peer.RequestAsync("session.list"), new { sessions = Array.Empty<object>() });
            }
            Task DeltaAsync(int sequence, string text) => peer.EventAsync(new
            {
                type = "message.delta", session_id = "chat", seq = sequence, replay_epoch = "epoch",
                execution_generation = 1, payload = new { text }
            });
            var use = window.UseGatewayAsync(client);
            await RefreshAsync();
            await use;
            var open = window.OpenAsync("stored-tip");
            var resume = await peer.RequestAsync("session.resume");
            Assert.True(resume.Params.GetProperty("omit_messages").GetBoolean());
            await peer.ResultAsync(resume, new
            {
                session_id = "chat", stored_session_id = "chat", subscription_id = "sub", replay_epoch = "epoch",
                last_sequence = 8, execution_generation = 1, revision = 5, running = true,
                messages_omitted = true, message_count = 1, messages = Array.Empty<object>(),
                transcript_cursor = "native-edge", partial_assistant = "One",
                info = new { title = "Live project", profile_id = "default" }
            });
            var recent = await peer.RequestAsync("session.transcript");
            Assert.Equal("native-edge", recent.Params.GetProperty("cursor").GetString());
            await DeltaAsync(9, " two");
            await peer.ResultAsync(recent, new
            {
                session_id = "chat", reset = false, next_cursor = "older",
                rows = new[] { new { row_kind = "message", row_id = 12, role = "user", text = "Count" } }
            });
            await RefreshAsync();
            await open;
            var chat = window.CurrentChat;
            try
            {
                await UntilAsync(() => chat.Items.LastOrDefault()?.Text == "One two", "The first gateway delta was dropped.");
                var partial = chat.Items[^1];
                var previous = chat.Items[0];
                Assert.True(partial.IsStreaming && chat.HasEarlier);
                chat.Draft = "A new idea";
                var loading = window.ReadHistoryAsync(chat);
                var older = await peer.RequestAsync("session.transcript");
                Assert.Equal("older", older.Params.GetProperty("cursor").GetString());
                await DeltaAsync(10, " three");
                await UntilAsync(() => partial.Text == "One two three", "An older page blocked live projection.");
                await peer.ResultAsync(older, new
                {
                    session_id = "chat", reset = false, next_cursor = (string?)null,
                    rows = new object[]
                    {
                        new { row_kind = "message", row_id = 5, role = "assistant", text = "Early preview", truncated = true },
                        new { row_kind = "message", role = "tool", name = "read_file", context = "readme.md" }
                    }
                });
                await loading;
                Assert.Null(chat.Warning);
                Assert.Equal(4, chat.Items.Count);
                Assert.True(chat.Items[0].Preview);
                Assert.False(chat.Items[0].HasActions || chat.Items[0].CanLoadFull);
                Assert.True(chat.Items[1].IsTool);
                Assert.Same(previous, chat.Items[2]);
                Assert.Same(partial, chat.Items[3]);
                Assert.False(chat.HasEarlier);
                Assert.True(chat.Busy);
                Assert.Equal("A new idea", chat.Draft);
                Assert.Equal("One two three", partial.Text);
            }
            finally
            {
                chat.Draft = "";
                chat.Busy = false;
            }
        });
    }
}
