using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Hermes.Gateway;
using Hermes.Gateway.Tests;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task DesktopDispatchPauseGroupShowsOnlyTheHeldRowsAndNeedsExplicitRelease()
    {
        await using var server = await TestGateway.StartAsync();
        await WithWindowAsync(async (window, _) =>
        {
            var client = new GatewayClient();
            var peer = await server.ConnectAsync(client);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
            string hold = Guid.NewGuid().ToString("N");
            var room = new
            {
                room_id = "design", name = "Release team",
                members = new[] { new { profile = "writer" }, new { profile = "reviewer" } }
            };
            var events = new[] { "Earlier discussion", "Review the changelog", "Draft release notes" }.Select((text, i) => new
            {
                seq = i + 1, room_id = "design", event_id = "input-" + i, kind = "message.user",
                actor = new { id = "you" }, payload = new { text }
            }).ToArray();
            int releases = 0;
            async Task RespondAsync()
            {
                try
                {
                    while (true)
                    {
                        var frame = await peer.ReadFrameAsync().WaitAsync(stop.Token);
                        var args = frame.GetProperty("params");
                        object result;
                        switch (frame.GetProperty("method").GetString())
                        {
                            case "session.list":
                                result = new { sessions = Array.Empty<object>() };
                                break;
                            case "groups.capabilities":
                                result = new { driver = true, methods = new[] { "groups.send", "groups.resume" } };
                                break;
                            case "groups.state":
                                object driver = releases == 0 ? new
                                {
                                    blocked = true, hold_id = hold, counts = new { queued = 2 },
                                    queued_input_seqs = new[] { 2, 3 }, can_resume = true
                                } : new { blocked = false };
                                result = new { room, driver_status = driver };
                                break;
                            case "groups.log":
                                result = new { events = events.Skip(args.GetProperty("since_seq").GetInt32()), cursor = 3, latest_seq = 3 };
                                break;
                            case "groups.resume":
                                Assert.Equal("design", args.GetProperty("room_id").GetString());
                                Assert.Equal(hold, args.GetProperty("hold_id").GetString());
                                releases++;
                                result = new { room_id = "design", resumed = 2 };
                                break;
                            default:
                                throw new InvalidOperationException("Unexpected group or session request.");
                        }
                        await peer.ResultAsync(new(frame.GetProperty("id"), args), result);
                    }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }

            var responding = RespondAsync();
            try
            {
                await window.UseGatewayAsync(client);
                await window.OpenGroupAsync("design");
                var chat = window.CurrentChat;
                Assert.Equal("Held · 2", chat.QueueLabel);
                Assert.False(chat.CanPost);
                Assert.False(window.PauseIndicator.IsVisible);
                chat.Draft = "/pause off";
                await window.SendAsync();
                Assert.Contains("stayed on your device", chat.Warning);
                Assert.False(window.Host.Pause.IsPaused);
                chat.Draft = "A separate draft";
                var review = window.ReviewGroupQueueAsync(chat);
                var sheet = await ModalAsync(window);
                Assert.Equal(["Review the changelog", "Draft release notes"],
                    sheet.Form.Children.OfType<SelectableTextBlock>().Select(row => row.Text));
                Frame(sheet, "group-queue");
                Click(sheet.Cancel);
                await review;
                Assert.Equal(0, releases);
                review = window.ReviewGroupQueueAsync(chat);
                Click((await ModalAsync(window)).Accept);
                await review;
                await UntilAsync(() => chat.CanPost && chat.QueueLabel == null, "The confirmed queue did not release.");
                Assert.Equal(1, releases);
                Assert.Equal("A separate draft", chat.Draft);
                chat.Draft = "";
            }
            finally
            {
                await stop.CancelAsync();
                await responding;
            }
        });
    }
}
