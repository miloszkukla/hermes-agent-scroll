using System.Text.Json;
using Hermes.Core;
using Hermes.Gateway;
using Microsoft.Data.Sqlite;

namespace Hermes.SessionServer.Tests;

public sealed class OrderedQueueTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    static async Task<(string Id, Events Events)> Begin(LocalApi api, GatewayClient client, string? existing = null)
    {
        api.Provider.Script = async call =>
        {
            if (api.Provider.Calls.Count > 1) return new("assistant", "ok");
            call.Delta("active");
            await Task.Delay(Timeout.Infinite, call.Token);
            throw new InvalidOperationException();
        };
        var id = existing == null ? (await client.CreateAsync(cancellationToken: Token)).Id :
            (await client.ResumeAsync(existing, Token)).Id;
        var events = new Events(client);
        await client.SubmitAsync(id, "first", "active", Token);
        await events.NextAsync("message.delta");
        return (id, events);
    }

    static Task<JsonElement> Snapshot(GatewayClient client, string id) =>
        client.RequestAsync("prompt.queue_snapshot", new { session_id = id }, Token);

    static JsonElement[] Queued(JsonElement snapshot) =>
        snapshot.GetProperty("pending").EnumerateArray().Where(row => row.GetProperty("status").GetString() == "queued").ToArray();

    static Dictionary<string, object> Reviewed(JsonElement snapshot)
    {
        var input = new Dictionary<string, object>
        {
            ["session_id"] = snapshot.GetProperty("session_id").GetString()!,
            ["execution_generation"] = snapshot.GetProperty("execution_generation").GetInt64(),
            ["expected_queue_held"] = snapshot.GetProperty("queue_held").GetBoolean(),
            ["expected_admission_ids"] = Queued(snapshot).Select(row => row.GetProperty("admission_id").GetString()!).ToArray()
        };
        if (snapshot.GetProperty("active_admission_id").GetString() is { } active) input["active_admission_id"] = active;
        return input;
    }

    static Dictionary<string, object> Change(JsonElement snapshot, string action, string? target = null, int position = 0,
        string text = "revised", string request = "reviewed")
    {
        var input = Reviewed(snapshot);
        input["action"] = action;
        input["request_id"] = request;
        if (target != null) input["admission_id"] = target;
        if (action == "move") input["position"] = position;
        if (action == "edit")
        {
            input["submission_id"] = "revised-input";
            input["text"] = text;
        }
        return input;
    }

    static Task<JsonElement> Update(GatewayClient client, object input) => client.RequestAsync("prompt.update_queue", input, Token);

    static async Task Rejected(GatewayClient client, string reason, object input, string method = "prompt.update_queue")
    {
        var error = await Assert.ThrowsAsync<GatewayRpcException>(() => client.RequestAsync(method, input, Token));
        Assert.Equal(reason, error.Message);
    }

    [Fact]
    public async Task GatewayReviewsStayBoundToTheTurnAndWaitingEntriesWithoutRemounting()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var (id, events) = await Begin(api, client);
        Assert.True(client.SupportsQueueUpdates);
        Task<GatewayQueueSnapshot> Read() => client.ReadQueueAsync(id, Token);
        var initial = await Read();
        Assert.True(initial.CanControlTurn && initial.CanEdit && initial.CanRemove && initial.CanEnqueue);
        Assert.Equal("active", Assert.Single(initial.Pending).InputId);
        Assert.Empty(initial.Queued);

        var first = await client.EnqueueAsync(initial, "one", Token);
        var second = await client.EnqueueAsync(await Read(), "two", Token);
        var reviewed = await Read();
        var moved = await client.MoveQueuedAsync(reviewed, second.AdmissionId, 0, Token);
        Assert.Equal([second.AdmissionId, first.AdmissionId], moved.AdmissionIds);
        var edited = await client.EditQueuedAsync(await Read(), second.AdmissionId, "corrected", Token);
        Assert.Equal(second.AdmissionId, Assert.Single(edited.Removed));
        Assert.Equal([edited.Receipt!.AdmissionId, first.AdmissionId], edited.AdmissionIds);
        var removed = await client.RemoveQueuedAsync(await Read(), first.AdmissionId, Token);
        Assert.Equal(first.AdmissionId, Assert.Single(removed.Removed));
        var waiting = Assert.Single((await Read()).Queued);
        Assert.Equal("corrected", waiting.Text);
        Assert.Equal(0, waiting.AttachmentCount);
        var cleared = await client.ClearQueueAsync(await Read(), Token);
        Assert.Equal(waiting.AdmissionId, Assert.Single(cleared.Removed));
        Assert.Empty(cleared.AdmissionIds);
        foreach (var expected in new[] { second.AdmissionId, first.AdmissionId, waiting.AdmissionId })
            Assert.Equal(expected, (await events.NextAsync("message.complete")).ReceiptId);

        var tail = await client.EnqueueAsync(await Read(), "tail", Token);
        var replacement = await client.ReplaceQueuedAsync(await Read(), tail.AdmissionId, "replacement", Token);
        Assert.Equal(tail.AdmissionId, (await events.NextAsync("message.complete")).ReceiptId);
        var transfer = await client.SteerQueuedAsync(await Read(), replacement.AdmissionId, Token);
        Assert.Equal("started", transfer.Status);
        var during = await Read();
        Assert.True(during.Pending[1].Steering);
        Assert.Empty(during.Queued);
        Assert.Equal("queued", (await client.SteerAsync(during, "discarded", Token)).GetProperty("status").GetString());
        await client.InterruptAsync(await Read(), true, Token);
        Assert.Equal(initial.ActiveAdmissionId, (await events.NextAsync("message.complete")).ReceiptId);
        var parked = await Read();
        Assert.True(parked.QueueHeld);
        Assert.False(parked.CanControlTurn);
        Assert.Equal(replacement.AdmissionId, Assert.Single(parked.Queued).AdmissionId);
        await client.ResumeQueueAsync(parked, Token);
        Assert.Equal(replacement.AdmissionId, (await events.NextAsync("message.complete")).ReceiptId);
        Assert.False((await Read()).CanEnqueue);
        Assert.Equal("replacement", api.Provider.Calls.Last().Messages[^1].Content);
        Assert.Equal(2, api.Provider.Calls.Count);
        Assert.DoesNotContain(events.All, e => e.Type == "session.snapshot");
    }

    [Fact]
    public async Task TwoViewersCanCommitOnlyOneChangeAgainstTheSameReview()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var first = await api.ConnectAsync();
        await using var second = await api.ConnectAsync();
        var (id, _) = await Begin(api, first);
        var left = await first.SubmitAsync(id, "left", cancellationToken: Token);
        var right = await first.SubmitAsync(id, "right", cancellationToken: Token);
        var snapshot = await Snapshot(first, id);
        var clear = Change(snapshot, "clear");
        await Rejected(second, "not_attached", clear);
        await Rejected(second, "not_attached", new { session_id = id }, "prompt.queue_snapshot");
        await second.ResumeAsync(id, Token);
        var edit = Change(snapshot, "edit", left.AdmissionId);
        var replies = await Task.WhenAll(Update(first, edit), Update(second, edit));
        Assert.Equal(replies[0].GetRawText(), replies[1].GetRawText());
        var updated = await Snapshot(first, id);
        var revised = replies[0].GetProperty("receipt").GetProperty("admission_id").GetString()!;
        var move = Change(updated, "move", right.AdmissionId, request: "move");
        var remove = Change(updated, "remove", right.AdmissionId, request: "discard");
        var actions = await Task.WhenAll(Try(first, move), Try(second, remove));
        Assert.Equal("queue_changed", Assert.Single(actions, s => s != null));
        var latest = await Snapshot(first, id);
        var other = await Snapshot(second, id);
        Assert.NotEqual(latest.GetProperty("subscription_id").GetString(), other.GetProperty("subscription_id").GetString());
        foreach (var field in latest.EnumerateObject().Where(field => field.Name != "subscription_id"))
            Assert.True(JsonElement.DeepEquals(field.Value, other.GetProperty(field.Name)), field.Name);
        string[] expected = actions[0] == null ? [right.AdmissionId, revised] : [revised];
        Assert.Equal(expected, Queued(latest).Select(row => row.GetProperty("admission_id").GetString()));
        Assert.Equal(expected, api.Registry.RestoreHeld(id).Select(row => row.Admission));
        Assert.Single(api.Provider.Calls);

        static async Task<string?> Try(GatewayClient client, object operation)
        {
            try { await Update(client, operation); return null; }
            catch (GatewayRpcException error) { return error.Message; }
        }
    }

    [Fact]
    public async Task ANewHoldRefusesStaleActionsEvenIfTheWaitingIdsAndGenerationAreUnchanged()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var (id, _) = await Begin(api, client);
        var queued = await client.SubmitAsync(id, "waiting", cancellationToken: Token);
        var before = await Snapshot(client, id);
        var stale = await client.ReadQueueAsync(id, Token);
        api.Host.Pause.Engage("private");
        var held = await client.ReadQueueAsync(id, Token);
        Assert.True(api.Host.Pause.Resume());
        Assert.False(stale.QueueHeld);
        Assert.True(held.QueueHeld);
        Assert.Equal(stale.ActiveAdmissionId, held.ActiveAdmissionId);
        Assert.Equal(stale.ExecutionGeneration, held.ExecutionGeneration);
        var priority = await Assert.ThrowsAsync<GatewayRpcException>(() => client.SendQueuedNextAsync(stale, queued.AdmissionId, Token));
        Assert.Equal("queue_changed", priority.Message);
        await Rejected(client, "queue_changed", Change(before, "clear"));
        await Rejected(client, "queue_changed", Reviewed(before), "prompt.resume_queue");
        var turn = Reviewed(before);
        turn.Remove("expected_admission_ids");
        await Rejected(client, "queue_changed", turn, "session.interrupt");
        turn["text"] = "stale";
        await Rejected(client, "queue_changed", turn, "session.steer");
        Assert.False(Assert.Single(api.Provider.Calls).Token.IsCancellationRequested);
        Assert.Equal("queued", (await client.ReceiptAsync(queued, Token)).Status);
        Assert.True((await client.ReadQueueAsync(id, Token)).QueueHeld);
    }

    [Fact]
    public async Task EditingAFullQueueUsesTheOriginalSlotAndTheSharedEncodedTextBudget()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var (id, _) = await Begin(api, client);
        var original = await client.SubmitAsync(id, "small", cancellationToken: Token);
        await client.SubmitAsync(id, new string('x', 32000), cancellationToken: Token);
        for (int i = 2; i < QueueUsage.QueueCapacity; i++)
            await client.SubmitAsync(id, $"other {i}", cancellationToken: Token);
        var full = await client.ReadQueueAsync(id, Token);
        Assert.False(full.CanEnqueue);
        var change = Change(await Snapshot(client, id), "edit", original.AdmissionId);
        change["text"] = new string('漢', 256 * 1024);
        await Rejected(client, "queue_full", change);
        Assert.Null(api.Registry.Find(id, submissionId: "revised-input"));
        Assert.Equal(original, await client.ReceiptAsync(original, Token));
        var edited = await client.EditQueuedAsync(full, original.AdmissionId, "shorter", Token);
        Assert.Equal(QueueUsage.QueueCapacity, edited.AdmissionIds.Count);
        Assert.Equal(edited.Receipt!.AdmissionId, edited.AdmissionIds[0]);
        Assert.Equal("shorter", (await client.ReadQueueAsync(id, Token)).Queued[0].Text);
        Assert.Single(api.Provider.Calls);
    }

    [Fact]
    public async Task ApiChatsRetainCancellationWithoutInteractiveEdits()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var (id, _) = await Begin(api, client, api.Registry.Create().Id);
        var waiting = await client.SubmitAsync(id, "waiting", cancellationToken: Token);
        var before = await Snapshot(client, id);
        await Rejected(client, "unsupported_control", Change(before, "edit", waiting.AdmissionId));
        await Rejected(client, "unsupported_control", Change(before, "move", waiting.AdmissionId));
        var review = await client.ReadQueueAsync(id, Token);
        Assert.False(review.CanEdit);
        Assert.True(review.CanRemove);
        var removed = await client.RemoveQueuedAsync(review, waiting.AdmissionId, Token);
        Assert.Equal(waiting.AdmissionId, Assert.Single(removed.Removed));
        Assert.Empty(removed.AdmissionIds);
        Assert.False(Assert.Single(api.Provider.Calls).Token.IsCancellationRequested);
    }

    [Fact]
    public async Task ASteeringTransferCannotBeWithdrawnFromItsLaterTurnWithAnOldReceipt()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var (id, events) = await Begin(api, client);
        api.Provider.Script = async call =>
        {
            call.Delta("now running");
            await Task.Delay(Timeout.Infinite, call.Token);
            throw new InvalidOperationException();
        };
        var draft = await client.SubmitAsync(id, "correction", cancellationToken: Token);
        var other = await client.SubmitAsync(id, "other", cancellationToken: Token);
        var transfer = await client.SteerQueuedAsync(draft, Token);
        var cleared = await client.ClearQueueAsync(await client.ReadQueueAsync(id, Token), Token);
        Assert.Equal(other.AdmissionId, Assert.Single(cleared.Removed));
        Assert.Equal(other.AdmissionId, (await events.NextAsync("message.complete")).ReceiptId);
        await client.InterruptAsync(id, true, Token);
        await events.NextAsync("message.complete");
        var parked = await client.ReadQueueAsync(id, Token);
        Assert.True(parked.QueueHeld);
        Assert.Equal(transfer.AdmissionId, Assert.Single(parked.Queued).AdmissionId);
        var stale = await Assert.ThrowsAsync<GatewayRpcException>(() => client.CancelAsync(transfer, Token));
        Assert.Equal("generation_conflict", stale.Message);
        var promoted = await client.SendQueuedNextAsync(parked, transfer.AdmissionId, Token);
        await events.NextAsync("message.delta");
        Assert.Equal("started", promoted.Status);
        Assert.True(promoted.ExecutionGeneration > transfer.ExecutionGeneration);
        stale = await Assert.ThrowsAsync<GatewayRpcException>(() => client.CancelAsync(transfer, Token));
        Assert.Equal("generation_conflict", stale.Message);
        Assert.False(api.Provider.Calls.Last().Token.IsCancellationRequested);
        await client.CancelAsync(promoted, Token);
        Assert.Equal(promoted.AdmissionId, (await events.NextAsync("message.complete")).ReceiptId);
    }

    [Fact]
    public async Task MissingScopeForeignEntriesAndIncompleteReviewsFailBeforeAnyAdmission()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var (id, _) = await Begin(api, client);
        var row = await client.SubmitAsync(id, "waiting", cancellationToken: Token);
        var before = await Snapshot(client, id);
        var privateId = api.Host.Store.Create().Id;
        var hidden = Change(before, "clear");
        hidden["session_id"] = privateId;
        await Rejected(client, "not_found", hidden);
        await Rejected(client, "not_found", new { session_id = privateId }, "prompt.queue_snapshot");
        hidden["session_id"] = id;
        hidden["profile"] = "another";
        await Rejected(client, "profile_mismatch", hidden);
        var other = await client.CreateAsync(cancellationToken: Token);
        var foreign = Change(before, "remove", row.AdmissionId);
        foreign["session_id"] = other.Id;
        foreign["execution_generation"] = other.ExecutionGeneration;
        foreign.Remove("active_admission_id");
        await Rejected(client, "queue_changed", foreign);

        var invalid = Change(before, "move", row.AdmissionId, 1);
        await Rejected(client, "invalid_params", invalid);
        invalid["position"] = -1;
        await Rejected(client, "invalid_params", invalid);
        invalid["position"] = 0;
        invalid["expected_admission_ids"] = new[] { row.AdmissionId, row.AdmissionId };
        await Rejected(client, "invalid_params", invalid);
        invalid.Remove("expected_admission_ids");
        await Rejected(client, "invalid_params", invalid);
        var partial = Reviewed(before);
        partial["text"] = "must not run";
        partial["submission_id"] = "unreviewed";
        await Rejected(client, "invalid_params", partial, "prompt.submit");
        partial["queued"] = true;
        partial.Remove("expected_admission_ids");
        await Rejected(client, "invalid_params", partial, "prompt.submit");
        var duplicate = Change(before, "edit", row.AdmissionId);
        duplicate["submission_id"] = "active";
        await Rejected(client, "admission_conflict", duplicate);
        Assert.Null(api.Registry.Find(id, submissionId: "unreviewed"));
        Assert.Equal(before.GetRawText(), (await Snapshot(client, id)).GetRawText());
        Assert.Single(api.Provider.Calls);
    }

    [Fact]
    public async Task EditKeepsTheImageAndItsPositionAndLostRepliesAreSafeAcrossOwnerRestart()
    {
        await using var api = new LocalApi();
        var image = new ChatAttachment("one.gif", "image/gif", "R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==");
        await api.StartAsync();
        string session, saved, replacement;
        GatewayReceipt one, two, three;
        Dictionary<string, object> edit;
        await using (var client = await api.ConnectAsync())
        {
            var (id, events) = await Begin(api, client);
            session = id;
            one = await client.SubmitImagesAsync(id, "caption", [image], "one", Token);
            two = await client.SubmitAsync(id, "second", "two", Token);
            three = await client.SubmitAsync(id, "third", "three", Token);
            await client.InterruptAsync(id, true, Token);
            await events.NextAsync("message.complete");
            var before = await Snapshot(client, id);
            Assert.True(before.GetProperty("queue_held").GetBoolean());
            Assert.Equal(1, Queued(before)[0].GetProperty("attachment_count").GetInt32());
            var move = Change(before, "move", three.AdmissionId, 0, request: "move");
            var moved = await Update(client, move);
            Assert.Equal([three.AdmissionId, one.AdmissionId, two.AdmissionId],
                moved.GetProperty("admission_ids").EnumerateArray().Select(i => i.GetString()));
            await Rejected(client, "queue_changed", Change(before, "clear"));
            edit = Change(await Snapshot(client, id), "edit", one.AdmissionId);
            var updated = await Update(client, edit);
            saved = updated.GetRawText();
            replacement = updated.GetProperty("receipt").GetProperty("admission_id").GetString()!;
            Assert.NotEqual(one.AdmissionId, replacement);
            Assert.Equal(one.AdmissionId, Assert.Single(updated.GetProperty("removed").EnumerateArray()).GetString());
            Assert.Equal("cancelled", (await client.ReceiptAsync(one, Token)).Outcome);
            Assert.Equal([three.AdmissionId, replacement, two.AdmissionId],
                updated.GetProperty("admission_ids").EnumerateArray().Select(i => i.GetString()));
            Assert.Equal(saved, (await Update(client, edit)).GetRawText());
            Assert.Equal(moved.GetRawText(), (await Update(client, move)).GetRawText());
            edit["text"] = "different";
            await Rejected(client, "request_conflict", edit);
            edit["text"] = "revised";
            await client.ReconnectAsync(Token);
            var parked = (await events.NextAsync("session.snapshot")).Snapshot!;
            Assert.True(parked.QueueHeld);
            Assert.Equal(["third", "revised", "second"], parked.Pending.Select(row => row.Text));
            Assert.Single(api.Provider.Calls);
        }

        await api.StartAsync();
        await using var next = await api.ConnectAsync();
        await Rejected(next, "not_attached", edit);
        var after = await next.ResumeAsync(session, Token);
        Assert.True(after.QueueHeld);
        Assert.Equal(["third", "revised", "second"], after.Pending.Select(row => row.Text));
        Assert.Equal(saved, (await Update(next, edit)).GetRawText());
        var resumed = new Events(next);
        await next.RequestAsync("prompt.resume_queue", Reviewed(await Snapshot(next, session)), Token);
        foreach (var wanted in new[] { three.AdmissionId, replacement, two.AdmissionId })
            Assert.Equal(wanted, (await resumed.NextAsync("message.complete")).ReceiptId);
        var sent = api.Provider.Calls.ElementAt(2).Messages[^1];
        Assert.Equal("revised", sent.Content);
        Assert.Equal(image, Assert.Single(sent.Attachments!));
        Assert.Equal(saved, (await Update(next, edit)).GetRawText());
        Assert.Empty(Queued(await Snapshot(next, session)));
        Assert.Equal(4, api.Provider.Calls.Count);
    }

    [Fact]
    public async Task StaleQueueAndTurnControlsCannotInterruptOrSteerAPromotedTurn()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        await using var remote = await api.ConnectAsync();
        var (id, events) = await Begin(api, client);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Provider.Script = async call =>
        {
            call.Delta("next");
            await release.Task.WaitAsync(call.Token);
            return new("assistant", "ok");
        };
        var promoted = await client.SubmitAsync(id, "next", cancellationToken: Token);
        var last = await client.SubmitAsync(id, "last", cancellationToken: Token);
        var previous = await remote.ResumeAsync(id, Token);
        var review = await Snapshot(client, id);
        await remote.InterruptAsync(id, Token);
        await events.NextAsync("message.complete");
        await events.NextAsync("message.delta");
        var current = await Snapshot(client, id);
        Assert.Equal(promoted.AdmissionId, current.GetProperty("active_admission_id").GetString());
        await Rejected(client, "generation_conflict", Change(review, "remove", promoted.AdmissionId));
        await Rejected(client, "generation_conflict", Change(review, "clear"));
        await Rejected(client, "generation_conflict", Change(review, "move", last.AdmissionId));
        await Rejected(client, "generation_conflict", Change(review, "edit", promoted.AdmissionId));
        var stale = Reviewed(review);
        stale["admission_id"] = last.AdmissionId;
        await Rejected(client, "generation_conflict", stale, "prompt.send_queued_next");
        await Rejected(client, "generation_conflict", stale, "prompt.steer_queued");
        await Rejected(client, "admission_started", new { session_id = id, admission_id = promoted.AdmissionId, queued_only = true },
            "prompt.cancel");
        var old = previous.Pending.Single(p => p.Status == "started");
        foreach (var generation in new[] { previous.ExecutionGeneration, current.GetProperty("execution_generation").GetInt64() })
        {
            var turn = new { session_id = id, execution_generation = generation, active_admission_id = old.AdmissionId };
            await Rejected(client, "generation_conflict", turn, "session.interrupt");
            await Rejected(client, "generation_conflict", new
            {
                session_id = id, execution_generation = generation, active_admission_id = old.AdmissionId, text = "wrong generation"
            }, "session.steer");
        }
        Assert.False(api.Provider.Calls.Last().Token.IsCancellationRequested);
        Assert.Equal(current.GetRawText(), (await Snapshot(client, id)).GetRawText());
        release.SetResult();
        Assert.Equal(promoted.AdmissionId, (await events.NextAsync("message.complete")).ReceiptId);
        Assert.Equal(last.AdmissionId, (await events.NextAsync("message.complete")).ReceiptId);
        Assert.Equal(3, api.Provider.Calls.Count);
        Assert.DoesNotContain(api.Host.Store.Messages(id), m => m.Content == "wrong generation");
    }

    [Fact]
    public async Task HeldAndOperatorPausedQueuesStayHeldUntilExplicitReleaseOrFinalRemoval()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var (id, events) = await Begin(api, client);
        var first = await client.SubmitAsync(id, "queued one", cancellationToken: Token);
        var second = await client.SubmitAsync(id, "queued two", cancellationToken: Token);
        await client.InterruptAsync(id, true, Token);
        await events.NextAsync("message.complete");
        var initial = await Snapshot(client, id);
        var add = Reviewed(initial);
        add["text"] = "queued three";
        add["queued"] = true;
        add["submission_id"] = "conditional";
        var third = await client.RequestAsync("prompt.submit", add, Token);
        Assert.Equal("queued", third.GetProperty("status").GetString());
        Assert.Equal(third.GetRawText(), (await client.RequestAsync("prompt.submit", add, Token)).GetRawText());
        var held = await Snapshot(client, id);
        Assert.True(held.GetProperty("queue_held").GetBoolean());
        await Rejected(client, "queue_changed", Reviewed(initial), "prompt.resume_queue");
        api.Host.Pause.Engage("private");
        await Rejected(client, "dispatch_paused", Change(held, "move", first.AdmissionId, 1));
        await Rejected(client, "dispatch_paused", Change(held, "edit", first.AdmissionId));
        var removed = await Update(client, Change(held, "remove", second.AdmissionId));
        Assert.Equal(second.AdmissionId, Assert.Single(removed.GetProperty("removed").EnumerateArray()).GetString());
        Assert.True(removed.GetProperty("queue_held").GetBoolean());
        var clear = Change(await Snapshot(client, id), "clear", request: "clear");
        var cleared = await Update(client, clear);
        Assert.Equal([first.AdmissionId, third.GetProperty("admission_id").GetString()],
            cleared.GetProperty("removed").EnumerateArray().Select(row => row.GetString()));
        Assert.False(cleared.GetProperty("queue_held").GetBoolean());
        Assert.Equal(cleared.GetRawText(), (await Update(client, clear)).GetRawText());
        Assert.Empty(Queued(await Snapshot(client, id)));
        foreach (var expected in new[] { second.AdmissionId, first.AdmissionId, third.GetProperty("admission_id").GetString() })
        {
            var completion = await events.NextAsync("message.complete");
            Assert.True(completion.IsQueueSettlement);
            Assert.Equal(expected, completion.ReceiptId);
        }
        Assert.True(api.Host.Pause.Resume());
        var unheld = Reviewed(await Snapshot(client, id));
        unheld["text"] = "must not run";
        unheld["queued"] = true;
        await Rejected(client, "queue_changed", unheld, "prompt.submit");
        Assert.Single(api.Provider.Calls);
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("move")]
    [InlineData("remove")]
    [InlineData("clear")]
    public async Task RejectedCommitRestoresOldOrderPayloadAndReceipts(string action)
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var (id, _) = await Begin(api, client);
        var old = await client.SubmitAsync(id, "old", "original", Token);
        var other = await client.SubmitAsync(id, "other", cancellationToken: Token);
        var before = await Snapshot(client, id);
        var update = Change(before, action, action == "clear" ? null : old.AdmissionId, 1);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(api.Host.Profile.Home, "api-sessions.db"), Pooling = false
        }.ToString());
        db.Open();
        using var inject = db.CreateCommand();
        inject.CommandText = """
            CREATE TRIGGER reject_update BEFORE INSERT ON edits
            BEGIN SELECT RAISE(FAIL, 'test only'); END;
            """;
        inject.ExecuteNonQuery();
        await Rejected(client, "internal_error", update);
        Assert.Equal(before.GetRawText(), (await Snapshot(client, id)).GetRawText());
        Assert.Equal(old, await client.ReceiptAsync(old, Token));
        Assert.Equal(other, await client.ReceiptAsync(other, Token));
        Assert.Null(api.Registry.Find(id, submissionId: "revised-input"));
        Assert.Equal(["old", "other"], api.Registry.RestoreHeld(id).Select(item => item.Input.Text));
        inject.CommandText = "DROP TRIGGER reject_update";
        inject.ExecuteNonQuery();
        var result = await Update(client, update);
        Assert.Equal(action, result.GetProperty("action").GetString());
        Assert.Equal(result.GetRawText(), (await Update(client, update)).GetRawText());
        Assert.Single(api.Provider.Calls);
    }

    [Fact]
    public async Task MovingAcrossAnInFlightCorrectionPreservesItsReservedPlaceIfItReturns()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var (id, events) = await Begin(api, client);
        var left = await client.SubmitAsync(id, "left", cancellationToken: Token);
        var correction = await client.SubmitAsync(id, "correction", cancellationToken: Token);
        var right = await client.SubmitAsync(id, "right", cancellationToken: Token);
        var before = await Snapshot(client, id);
        await client.SteerQueuedAsync(correction, Token);
        await Rejected(client, "queue_changed", Change(before, "clear"));
        var transfer = await Snapshot(client, id);
        Assert.Equal([left.AdmissionId, right.AdmissionId], Queued(transfer).Select(row => row.GetProperty("admission_id").GetString()));
        await Rejected(client, "invalid_params", Change(transfer, "remove", correction.AdmissionId));
        await Update(client, Change(transfer, "move", left.AdmissionId, 1));
        var moved = await client.ResumeAsync(id, Token);
        Assert.Equal(["first", "right", "correction", "left"], moved.Pending.Select(row => row.Text));
        Assert.True(moved.Pending[2].Steering);
        await client.InterruptAsync(id, true, Token);
        await events.NextAsync("message.complete");
        var parked = await client.ResumeAsync(id, Token);
        Assert.True(parked.QueueHeld);
        Assert.Equal(["right", "correction", "left"], parked.Pending.Select(row => row.Text));
        Assert.Equal(parked.Pending.Select(row => row.Text), api.Registry.RestoreHeld(id).Select(item => item.Input.Text));
        Assert.Single(api.Provider.Calls);
    }
}
