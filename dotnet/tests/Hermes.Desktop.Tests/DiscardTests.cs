using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Hermes.Gateway;
using Hermes.Gateway.Tests;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static JsonObject DiscardState(bool native, bool settled = false, bool changed = false, bool completed = false)
    {
        JsonNode Row(string id, int seq, int? generation) => JsonSerializer.SerializeToNode(new
        {
            @ref = new { session_id = "chat", profile_id = "default" }, admission_id = id, input_id = "input-" + id,
            sequence = seq, authority_epoch = generation == null ? 5 : 2, execution_generation = generation,
            status = generation == null ? "queued" : "unknown", outcome = (string?)null, text = generation == null ? "Private input" : "",
            steering = false, controls = generation == null ? new[] { "replace" } : [], attachment_count = 0
        })!;
        var rows = new JsonArray();
        if (!settled)
        {
            rows.Add(Row("original", 11, 6));
            rows.Add(Row("followup", 12, 6));
        }
        rows.Add(Row(changed ? "changed" : "waiting", 13, null));
        var state = JsonSerializer.SerializeToNode(new
        {
            session_id = "chat", stored_session_id = "chat", subscription_id = "mount", authority_epoch = 5,
            running = false, queue_held = true, execution_generation = 8, pending = rows
        })!.AsObject();
        if (native)
        {
            state["profile_id"] = "default";
            state["source"] = "gui";
            state["instance_id"] = "instance";
            state["pending_complete"] = true;
            state["active_admission_id"] = null;
        }
        else
        {
            state["last_sequence"] = 0;
            state["revision"] = settled ? 5 : 4;
            state["replay_epoch"] = "replay";
            state["info"] = new JsonObject { ["profile_id"] = "default", ["source"] = "gui", ["title"] = "Review report" };
            var messages = new JsonArray(new JsonObject
            {
                ["row_id"] = 11, ["role"] = "user", ["text"] = "Check my report", ["interrupted"] = settled && !completed
            });
            if (completed) messages.Add(new JsonObject { ["row_id"] = 12, ["role"] = "assistant", ["text"] = "Recovered result" });
            state["messages"] = messages;
        }
        return state;
    }

    private static object DiscardReceipt(string id, string outcome) => new
    {
        @ref = new { profile_id = "default", session_id = "chat" },
        admission_id = id, authority_epoch = 2, execution_generation = 6, sequence = id == "original" ? 11 : 12,
        status = "terminal", outcome
    };

    [AvaloniaTheory]
    [InlineData("decline")]
    [InlineData("draft")]
    [InlineData("changed")]
    [InlineData("interrupted")]
    [InlineData("completed")]
    [InlineData("unconfirmed")]
    [InlineData("mixed")]
    [InlineData("stale")]
    [InlineData("moved")]
    [InlineData("queue")]
    public async Task DesktopDiscardReviewsTheExactLostGroupAndNeverResubmitsIt(string outcome)
    {
        await using var server = await TestGateway.StartAsync();
        await WithWindowAsync(async (window, _) =>
        {
            var client = new GatewayClient();
            var connection = client.ConnectAsync(server.Endpoint, "discard", Token);
            var peer = await server.HandshakeAsync("discard", queueUpdates: true, discard: true);
            await connection;
            async Task RefreshAsync()
            {
                for (int i = 0; i < 2; i++)
                    await peer.ResultAsync(await peer.RequestAsync("session.list"), new { sessions = Array.Empty<object>() });
            }
            var use = window.UseGatewayAsync(client);
            await RefreshAsync();
            await use;
            var open = window.OpenAsync("chat");
            await peer.ResultAsync(await peer.RequestAsync("session.resume"), DiscardState(false));
            await RefreshAsync();
            await open;
            var chat = window.CurrentChat;
            try
            {
                Assert.True(chat.NeedsRecovery);
                Assert.False(chat.Busy);
                Assert.Equal("Review lost turns", chat.QueueLabel);
                chat.Draft = "My draft";
                chat.Files.Add(DraftImage);
                await window.SendAsync();
                Assert.Equal("My draft", chat.Draft);
                Assert.Contains("/discard", chat.Warning);
                bool menu = outcome is "completed" or "unconfirmed" or "mixed" or "moved";
                if (!menu) chat.Draft = outcome == "queue" ? "/q list" : "/discard followup";
                var sending = menu ? window.ReviewDiscardAsync(chat) : window.SendAsync();
                await peer.ResultAsync(await peer.RequestAsync("prompt.queue_snapshot"), DiscardState(true));
                await UntilAsync(() => sending.IsCompleted || window.OwnedWindows.Any(w => w.IsVisible), "No recovery review appeared.");
                Assert.False(sending.IsCompleted, chat.Warning);
                if (menu || outcome == "queue")
                {
                    var choices = await ModalAsync(window);
                    Assert.Equal("Review lost turns · Hermes", choices.Title);
                    if (outcome == "completed") Frame(choices, "discard-list");
                    Click(ButtonNamed(choices, "Review"));
                }
                var sheet = await ModalAsync(window);
                var input = Assert.Single(sheet.Form.Children.OfType<TextBox>());
                Assert.True(input.IsReadOnly);
                Assert.Contains("Gateway profile   \"default\"", input.Text);
                Assert.Contains("Owner   \"instance\"", input.Text);
                Assert.Contains("original", input.Text);
                Assert.Contains("followup", input.Text);
                Assert.Contains("waiting", input.Text);
                Assert.DoesNotContain("Private input", input.Text);
                if (outcome == "interrupted") Frame(sheet, "discard-review");
                if (outcome == "draft") chat.Draft = "A later draft";
                Click(outcome == "decline" ? sheet.Cancel : sheet.Accept);
                if (outcome is "draft" or "decline")
                {
                    await sending;
                    Assert.True(chat.NeedsRecovery);
                    Assert.Equal(outcome == "draft" ? "A later draft" : "/discard followup", chat.Draft);
                    return;
                }
                await peer.ResultAsync(await peer.RequestAsync("prompt.queue_snapshot"), DiscardState(true, changed: outcome == "changed"));
                if (outcome == "changed")
                {
                    await sending;
                    Assert.True(chat.NeedsRecovery);
                    Assert.Equal("/discard followup", chat.Draft);
                    return;
                }
                var write = await peer.RequestAsync("prompt.resolve_unknown");
                string target = menu || outcome == "queue" ? "original" : "followup";
                Assert.Equal(target, write.Params.GetProperty("admission_id").GetString());
                Assert.Equal(6, write.Params.GetProperty("execution_generation").GetInt64());
                if (outcome is "unconfirmed" or "mixed" or "moved")
                {
                    await peer.ResultAsync(write, new { ok = true });
                    await sending;
                    Assert.Equal("Check receipt", chat.QueueLabel);
                    Assert.Equal("My draft", chat.Draft);
                    sending = window.ReviewDiscardAsync(chat);
                    foreach (var member in new[] { "original", "followup" })
                    {
                        var read = await peer.RequestAsync("prompt.receipt");
                        Assert.Equal(member, read.Params.GetProperty("admission_id").GetString());
                        var receipt = JsonSerializer.SerializeToNode(DiscardReceipt(member,
                            outcome == "mixed" && member == "original" ? "failed" : "interrupted"))!.AsObject();
                        if (outcome == "moved")
                        {
                            receipt["status"] = "unknown";
                            receipt["outcome"] = null;
                        }
                        await peer.ResultAsync(read, receipt);
                    }
                }
                else await peer.ResultAsync(write, DiscardReceipt(target, outcome is "stale" or "queue" ? "interrupted" : outcome));
                var fresh = DiscardState(false, settled: outcome is not ("stale" or "moved"), completed: outcome == "completed");
                if (outcome == "moved") fresh["pending"]![0]!["execution_generation"] = 7;
                await peer.ResultAsync(await peer.RequestAsync("session.resume"), fresh);
                await sending;
                if (outcome is "mixed" or "moved" or "stale")
                {
                    Assert.True(chat.NeedsRecovery);
                    Assert.Equal("Check receipt", chat.QueueLabel);
                    Assert.Contains("unconfirmed", chat.Warning);
                    Assert.Equal(menu ? "My draft" : "/discard followup", chat.Draft);
                    return;
                }
                Assert.True(chat.IsNotice, chat.Warning);
                Assert.False(chat.NeedsRecovery);
                Assert.True(chat.QueueHeld);
                Assert.Equal("waiting", Assert.Single(chat.Pending).AdmissionId);
                Assert.Equal(menu ? "My draft" : "", chat.Draft);
                Assert.Equal(outcome != "completed", chat.Items.Single(row => row.IsUser).Interrupted);
                if (outcome == "completed") Assert.Equal("Recovered result", chat.Items.Last().Text);
            }
            finally
            {
                Assert.Same(DraftImage, Assert.Single(chat.Files));
                chat.Files.Clear();
                chat.Draft = "";
                chat.Busy = false;
            }
        });
    }

    [AvaloniaTheory]
    [InlineData("/discard unknown-id")]
    [InlineData("/q /discard selected")]
    [InlineData("/s /discard selected")]
    public Task DesktopDiscardIsNeverAQueuedOrPrivateProviderPrompt(string draft) =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = draft;
            await window.SendAsync();
            Assert.True(chat.HasWarning, draft);
            Assert.Equal(draft, chat.Draft);
            Assert.Empty(chat.LocalQueue);
            Assert.Empty(window.Host.Store.List());
        });
}
