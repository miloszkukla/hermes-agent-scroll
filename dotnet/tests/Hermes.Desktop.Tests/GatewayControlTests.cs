using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Desktop.Views;
using Hermes.Gateway;
using Hermes.Gateway.Tests;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static object ControlFixture(string status = "paused", string title = "Publish the quick start") => new
    {
        revision = "r-" + status, updated_at = 2000,
        goal = new
        {
            title, status, turns_used = 2, max_turns = 8, created_at = 1000, updated_at = 2000,
            contract = new { outcome = "Publish the guide", verification = "All links work", constraints = "", boundaries = "", stop_when = "" },
            subgoals = new[] { "Check the launch command", "Test the example" }, gates = Array.Empty<object>()
        },
        loop = new
        {
            prompt = "Inspect the release job", status, mode = "interval", interval_seconds = 600.0, current_delay = 600.0,
            times = 5, until = "Job finished", max_ticks = 100, ticks_fired = 2, created_at = 1200,
            last_fired_at = 1700, next_due_at = 2300, awaiting_response = false, deferred_by_goal = false
        },
        heartbeat = new { prompt = "Check delivery", status, interval_seconds = 900, created_at = 1300,
            last_fired_at = 1750, fire_count = 1 }
    };

    private static async Task ReplyControlsAsync(Peer peer, object state) =>
        await peer.ResultAsync(await peer.RequestAsync("session.control.read"), new { control = state });

    private static async Task WithControlWindowAsync(Func<MainWindow, Peer, Task> test)
    {
        await using var server = await TestGateway.StartAsync();
        await WithWindowAsync(async (window, _) =>
        {
            var client = new GatewayClient();
            var peer = await server.ConnectAsync(client);
            async Task ListAsync()
            {
                foreach (var _ in Enumerable.Range(0, 2))
                    await peer.ResultAsync(await peer.RequestAsync("session.list"), new { sessions = Array.Empty<object>() });
            }
            var use = window.UseGatewayAsync(client);
            await ListAsync();
            await use;
            var open = window.OpenAsync("chat");
            await peer.ReplySnapshotAsync(await peer.RequestAsync("session.resume"));
            await ListAsync();
            await open;
            var activity = window.ShowActivityAsync();
            await ReplyControlsAsync(peer, ControlFixture());
            await activity;
            try { await test(window, peer); }
            finally
            {
                foreach (var sheet in window.OwnedWindows.OfType<Sheet>().ToList()) sheet.Close(false);
                window.CurrentChat.Draft = "";
                window.CurrentChat.Files.Clear();
            }
        });
    }

    private static Button ControlButton(MainWindow window, string label)
    {
        window.UpdateLayout();
        return window.Inspector.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == label);
    }

    [AvaloniaFact]
    public Task GatewayControlReviewRejectsAStaleActionAndRendersTheNewCards() =>
        WithControlWindowAsync(async (window, peer) =>
        {
            Frame(window, "gateway-controls");
            Assert.NotNull(ControlButton(window, "Resume loop"));
            Assert.NotNull(ControlButton(window, "Resume heartbeat"));
            Click(ControlButton(window, "Clear goal"));
            var review = await ModalAsync(window);
            Assert.Equal("Clear goal? · Hermes", review.Title);
            await peer.EventAsync(new { type = "session.control.update", session_id = "chat", replay_epoch = "epoch", seq = 1,
                payload = new { control = ControlFixture("active", "A different goal") } });
            bool Shows(string label) => window.Inspector.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == label);
            await UntilAsync(() => Shows("A different goal"), "A remote replacement was not shown.");
            Click(review.Accept);
            await ReplyControlsAsync(peer, ControlFixture("active", "A different goal"));
            await UntilAsync(() => window.CurrentChat.Warning?.Contains("changed") == true, "The stale action was not rejected.");
            await UntilAsync(() => Shows("A different goal"), "The refreshed cards did not arrive.");
            Assert.NotNull(ControlButton(window, "Pause goal"));
            Assert.True(Shows("No plan in this session."));
            Assert.Empty(window.Host.Store.List());
        });

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task GatewayContinuationRequiresSeparateReviewAndNeverCopiesTheDraft(bool send) =>
        WithControlWindowAsync(async (window, peer) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "personal draft";
            chat.Files.Add(DraftImage);
            Click(ControlButton(window, "Resume goal"));
            var review = await ModalAsync(window);
            Assert.Equal("Resume goal? · Hermes", review.Title);
            Click(review.Accept);
            await ReplyControlsAsync(peer, ControlFixture());
            var change = await peer.RequestAsync("session.control");
            Assert.Equal("goal.resume", change.Params.GetProperty("action").GetString());
            const string text = "Continue the reviewed shared task.";
            string proof = "1000:2000:" + text.Length + ":" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
            await peer.ResultAsync(change, new
            {
                control = ControlFixture("active"),
                dispatch = new { type = "send", display = "/goal resume", message = text,
                    output = (string?)null, notice = (string?)null }, goal_resume = proof
            });
            var continuation = await ModalAsync(window);
            Assert.Equal("Send continuation? · Hermes", continuation.Title);
            Assert.Contains(continuation.Form.Children.OfType<SelectableTextBlock>(), t => t.Text == text);
            Assert.DoesNotContain(continuation.Form.Children.OfType<TextBlock>(), t => t.Text?.Contains(proof) == true);
            Click(send ? continuation.Accept : continuation.Cancel);
            if (send)
            {
                await ReplyControlsAsync(peer, ControlFixture("active"));
                var submit = await peer.RequestAsync("prompt.submit");
                Assert.Equal(proof, submit.Params.GetProperty("goal_resume").GetString());
                Assert.Equal(text, submit.Params.GetProperty("text").GetString());
                Assert.False(submit.Params.TryGetProperty("attachments", out _));
                await peer.ResultAsync(submit, new
                {
                    admission_id = "accepted", @ref = new { profile_id = "default", session_id = "chat" }, status = "queued"
                });
                await UntilAsync(() => !chat.Submitting, "The submission did not finish.");
            }
            else await UntilAsync(() => chat.Warning?.Contains("No follow-up") == true, "The declined proposal was not acknowledged.");
            Assert.Equal("personal draft", chat.Draft);
            Assert.Equal(DraftImage, Assert.Single(chat.Files));
            Assert.Empty(window.Host.Store.List());
        });
}
