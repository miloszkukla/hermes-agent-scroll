using System.Text.Json;
using Hermes.Core;
using Hermes.Gateway;
using Microsoft.Data.Sqlite;
using Socket = Hermes.SessionServer.Tests.SideQuestionTests.Socket;

namespace Hermes.SessionServer.Tests;

public sealed class DiscardTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    static Receipt Queue(LocalApi api, string id, string text)
    {
        var input = new HeldInput(text, []);
        return api.Registry.Accept(id, Wire.Id(), Wire.Digest(new { text, images = input.Images }), input.Encode(), null);
    }

    static Receipt Start(LocalApi api, bool save = true, string? id = null)
    {
        id ??= api.Registry.Create(null, null, null, "gui", null, null).Id;
        var active = api.Registry.Start(Queue(api, id, "original"));
        if (save) Commit(api, active, "original");
        return active;
    }

    static void Commit(LocalApi api, Receipt receipt, string text)
    {
        var row = api.Host.Store.Append(receipt.SessionId, new("user", text));
        api.Registry.RecordInput(receipt.SessionId, row.Sequence, receipt.SubmissionId);
    }

    static object? Sql(LocalApi api, string sql, bool transcript = false)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = transcript ? api.Host.Profile.SessionsPath : Path.Combine(api.Host.Profile.Home, "api-sessions.db"),
            Pooling = false
        }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    static object Target(Receipt receipt) => new
    {
        session_id = receipt.SessionId, admission_id = receipt.AdmissionId, execution_generation = receipt.Generation
    };

    static async Task<JsonElement> Resolve(LocalApi api, Receipt target, string? refusal = null)
    {
        using var wire = new Socket();
        await wire.Mount(api, target.SessionId);
        return await wire.Call("prompt.resolve_unknown", Target(target), refusal, skipEvents: true);
    }

    static async Task Rejected(string reason, Func<Task> action) =>
        Assert.Equal(reason, (await Assert.ThrowsAsync<GatewayRpcException>(action)).Message);

    [Fact]
    public async Task RecoveredTurnAndFollowersWaitForTwoDistinctOperatorDecisions()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        var original = Start(api);
        var id = original.SessionId;
        api.Host.Store.Append(id, new("assistant", "using a tool", [new ToolCall("once", "write_file", "{}")]));
        api.Host.Store.Append(id, new("tool", "saved already", ToolCallId: "once", ToolName: "write_file"));
        var follower = Queue(api, id, "next");
        await api.StartAsync();

        await using (var client = await api.ConnectAsync())
        {
            var snapshot = await client.ResumeAsync(id, Token);
            Assert.True(snapshot.QueueHeld);
            Assert.Equal(["unknown", "queued"], snapshot.Pending.Select(p => p.Status));
            Assert.Equal("unknown", (await client.SubmitAsync(id, "original", original.SubmissionId, Token)).Status);
            Assert.Throws<InvalidOperationException>(() => api.Registry.BeginTurn(id));
            await Rejected("unknown_execution", () => client.SubmitAsync(id, "new", cancellationToken: Token));
            await Rejected("unknown_execution", () => client.ResumeQueueAsync(id, Token));
            await Rejected("unknown_execution", () => client.SteerAsync(id, "wrong", Token));
            await Rejected("unknown_execution", () => client.RequestAsync("prompt.btw", new { session_id = id, text = "side" }, Token));
            await Rejected("unknown_execution", () => client.RequestAsync("prompt.send_queued_next", new
            {
                session_id = id, admission_id = follower.AdmissionId
            }, Token));
            Assert.Empty(api.Provider.Calls);

            var read = await client.ReadDiscardAsync(id, Token);
            Assert.True(read.OwnerEpoch > original.Epoch);
            Assert.Equal(original.AdmissionId, Assert.Single(read.Unknown).AdmissionId);
            Assert.Equal(follower.AdmissionId, Assert.Single(read.Waiting).AdmissionId);
            var events = new Events(client);
            var terminal = await client.ResolveUnknownAsync(read.Review(original.AdmissionId), Token);
            Assert.Equal("terminal", terminal.Status);
            Assert.Equal("interrupted", terminal.Outcome);
            Assert.Equal(original.Epoch, (await Resolve(api, original)).GetProperty("authority_epoch").GetInt64());
            var update = await events.NextAsync("session.updated");
            Assert.Equal("resolve_unknown", update.Payload.GetProperty("operation").GetString());
            Assert.Equal(api.Host.Store.Messages(id)[0].Sequence, update.Payload.GetProperty("interrupted_row_id").GetInt64());
            Assert.Equal(api.Host.Store.Messages(id)[0].Sequence, update.InterruptedSequence);
            Assert.DoesNotContain("original", update.Payload.GetRawText());
            var change = await events.NextAsync("session.info");
            Assert.True(change.QueueHeld);
            Assert.Equal(follower.AdmissionId, Assert.Single(change.Pending!).AdmissionId);
            Assert.Empty(api.Provider.Calls);
            Assert.Empty(api.Host.Store.VisibleActiveMessages(id));
            Assert.Equal(["original", "using a tool", "saved already"], api.Host.Store.Messages(id).Select(m => m.Content));
        }

        await api.StartAsync();
        await using var resumed = await api.ConnectAsync();
        var fresh = await resumed.ResumeAsync(id, Token);
        Assert.True(fresh.QueueHeld);
        Assert.Equal(fresh.Messages[0].Sequence, Assert.Single(fresh.InterruptedSequences));
        var page = await resumed.RequestAsync("session.transcript", new { session_id = id }, Token);
        var interrupted = Assert.Single(page.GetProperty("rows").EnumerateArray(), row => row.GetProperty("interrupted").GetBoolean());
        Assert.Equal("original", interrupted.GetProperty("text").GetString());
        var prior = api.Registry.State(id);
        Assert.Equal("interrupted", (await Resolve(api, original)).GetProperty("outcome").GetString());
        Assert.Equal(prior, api.Registry.State(id));
        Assert.Empty(api.Provider.Calls);
        var seen = new Events(resumed);
        await resumed.ResumeQueueAsync(id, Token);
        Assert.Equal(follower.AdmissionId, (await seen.NextAsync("message.complete")).ReceiptId);
        var request = Assert.Single(api.Provider.Calls);
        Assert.Equal("next", Assert.Single(request.Messages, m => m.Role == "user").Content);
        Assert.DoesNotContain(request.Messages, m => m.Content == "saved already");
        Assert.Equal("interrupted", (await resumed.SubmitAsync(id, "original", original.SubmissionId, Token)).Outcome);
        Assert.Equal(5, api.Host.Store.Messages(id).Count(m => m.Role != "system"));
    }

    [Fact]
    public async Task GroupSettlementIsAllOrNothingAndRestartsOnlyFinishTheRecordedDecision()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        var root = Start(api);
        var id = root.SessionId;
        var correction = api.Registry.Transfer(Queue(api, id, "correction"), root.Generation);
        Commit(api, correction, "correction");
        var missing = api.Registry.Transfer(Queue(api, id, "undelivered"), root.Generation);
        api.Host.Store.Append(id, new("assistant", "captured"));
        await api.StartAsync();
        Sql(api, $"""
            CREATE TRIGGER reject_one BEFORE UPDATE OF status ON admissions
            WHEN OLD.id='{missing.AdmissionId}' AND NEW.status='terminal' BEGIN SELECT RAISE(FAIL,'test'); END;
            """);

        await using (var client = await api.ConnectAsync())
        {
            await client.ResumeAsync(id, Token);
            var lost = await client.ReadDiscardAsync(id, Token);
            var reviewed = lost.Review(correction.AdmissionId);
            Assert.Equal([root.AdmissionId, correction.AdmissionId, missing.AdmissionId], reviewed.Group.Select(x => x.AdmissionId));
            await Resolve(api, correction, "outcome_unknown");
            Assert.Equal(3L, Sql(api, "SELECT COUNT(*) FROM admissions WHERE status='unknown'"));
            Assert.Equal(0L, Sql(api, "SELECT COUNT(*) FROM resolved_admissions"));
            Assert.Equal(1L, Sql(api, "SELECT COUNT(*) FROM api_discard_proofs", true));
            await Rejected("unknown_execution", () => client.SubmitAsync(id, "new", cancellationToken: Token));
        }

        var revision = api.Registry.State(id).Revision;
        Sql(api, "DROP TRIGGER reject_one");
        await api.StartAsync();
        await using var again = await api.ConnectAsync();
        Assert.Empty((await again.ResumeAsync(id, Token)).Pending);
        var saved = await again.RequestAsync("session.transcript", new { session_id = id }, Token);
        Assert.DoesNotContain(saved.GetProperty("rows").EnumerateArray(), row => row.GetProperty("interrupted").GetBoolean());
        foreach (var member in new[] { root, correction, missing })
        {
            var result = await Resolve(api, member);
            Assert.Equal(member.AdmissionId, result.GetProperty("admission_id").GetString());
            Assert.Equal(member == missing ? "interrupted" : "completed", result.GetProperty("outcome").GetString());
            if (member != root)
                Assert.Equal(member == missing ? "unknown" : "consumed", result.GetProperty("steer_evidence").GetString());
        }
        Assert.Equal(3L, Sql(api, "SELECT COUNT(*) FROM resolved_admissions"));
        Assert.Equal(1L, Sql(api, "SELECT COUNT(*) FROM api_discard_proofs", true));
        Assert.Equal(revision + 1, api.Registry.State(id).Revision);
        Assert.Equal(["original", "correction", "captured"], api.Host.Store.VisibleActiveMessages(id).Select(m => m.Content));
        Assert.Empty(api.Provider.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingFirstCommitOrTamperedTranscriptCannotCompleteOnRestart(bool rejectFirst)
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        var root = Start(api);
        var id = root.SessionId;
        await api.StartAsync();
        Sql(api, rejectFirst
            ? "CREATE TRIGGER stop BEFORE INSERT ON api_discard_proofs BEGIN SELECT RAISE(FAIL,'test'); END;"
            : "CREATE TRIGGER stop BEFORE INSERT ON resolved_admissions BEGIN SELECT RAISE(FAIL,'test'); END;",
            transcript: rejectFirst);
        await using (var client = await api.ConnectAsync())
        {
            await client.ResumeAsync(id, Token);
            await Resolve(api, root, "outcome_unknown");
            Assert.Equal(rejectFirst ? 1 : 0, api.Host.Store.VisibleActiveMessages(id).Count);
        }
        Sql(api, "DROP TRIGGER stop", transcript: rejectFirst);
        if (!rejectFirst) Sql(api, "UPDATE messages SET content='changed' WHERE role='user'", true);
        await api.StartAsync();
        await using var retry = await api.ConnectAsync();
        Assert.Equal("unknown", Assert.Single((await retry.ResumeAsync(id, Token)).Pending).Status);
        Assert.Throws<InvalidOperationException>(() => api.Registry.BeginTurn(id));
        Assert.Empty(api.Provider.Calls);
        if (rejectFirst) Assert.Equal("interrupted", (await Resolve(api, root)).GetProperty("outcome").GetString());
        else await Resolve(api, root, "unknown_execution");
    }

    [Fact]
    public async Task CurrentAuthoritySubscriptionMemberOrderAndHoldAreCheckedBeforeMutation()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        var root = Start(api);
        var id = root.SessionId;
        var correction = api.Registry.Transfer(Queue(api, id, "correction"), root.Generation);
        Commit(api, correction, "correction");
        var waiting = Queue(api, id, "waiting");
        var unrelated = Start(api);
        await api.StartAsync();
        using var owner = new Socket();
        var mounted = await owner.Mount(api, id);
        var sub = mounted.GetProperty("subscription_id").GetString()!;
        Dictionary<string, object?> Expected() => new()
        {
            ["session_id"] = id, ["admission_id"] = root.AdmissionId, ["execution_generation"] = root.Generation,
            ["subscription_id"] = sub, ["expected_authority_epoch"] = api.Registry.Epoch,
            ["expected_session_generation"] = root.Generation,
            ["expected_unknown_admission_ids"] = new[] { root.AdmissionId, correction.AdmissionId },
            ["expected_admission_ids"] = new[] { waiting.AdmissionId }, ["expected_queue_held"] = true
        };
        async Task Refuse(string field, object? value, string reason)
        {
            var args = Expected();
            args[field] = value;
            await owner.Call("prompt.resolve_unknown", args, reason);
        }

        await Refuse("session_id", unrelated.SessionId, "not_attached");
        await Refuse("admission_id", unrelated.AdmissionId, "not_found");
        await Refuse("profile", "private", "profile_mismatch");
        await Refuse("subscription_id", "old", "not_attached");
        await Refuse("expected_authority_epoch", root.Epoch, "not_attached");
        await Refuse("expected_session_generation", root.Generation + 1, "stale_generation");
        await Refuse("execution_generation", 0, "invalid_params");
        await Refuse("execution_generation", root.Generation + 1, "stale_generation");
        await Refuse("execution_generation", "1", "invalid_params");
        await Refuse("expected_unknown_admission_ids", new[] { root.AdmissionId }, "stale_generation");
        await Refuse("expected_unknown_admission_ids", new[] { root.AdmissionId, root.AdmissionId }, "invalid_params");
        await Refuse("expected_admission_ids", Array.Empty<string>(), "queue_changed");
        await Refuse("expected_queue_held", false, "queue_changed");
        await Refuse("force", true, "invalid_params");
        Assert.Equal(0L, Sql(api, "SELECT COUNT(*) FROM api_discard_proofs", true));
        Assert.Equal(2, api.Host.Store.VisibleActiveMessages(id).Count);

        var revision = api.Registry.State(id).Revision;
        using var peer = new Socket();
        await peer.Mount(api, id);
        var same = await Task.WhenAll(owner.Call("prompt.resolve_unknown", Expected(), skipEvents: true),
            peer.Call("prompt.resolve_unknown", Target(root), skipEvents: true));
        Assert.Equal(same[0].GetRawText(), same[1].GetRawText());
        Assert.Equal(revision + 1, api.Registry.State(id).Revision);
        Assert.Single(api.Registry.Unsettled(unrelated.SessionId));
        Assert.Equal("needs_confirmation", (await Resolve(api, correction)).GetProperty("steer_evidence").GetString());
        using var reopened = new Socket();
        var rows = (await reopened.Mount(api, id)).GetProperty("messages");
        Assert.Equal("original", Assert.Single(rows.EnumerateArray(), r => r.GetProperty("interrupted").GetBoolean())
            .GetProperty("text").GetString());
        Assert.Equal("waiting", Assert.Single(api.Registry.RestoreHeld(id)).Input.Text);
        Assert.Empty(api.Provider.Calls);
    }

    [Fact]
    public async Task ActiveTurnAndOrdinaryTerminalReceiptCannotBeReclassified()
    {
        await using var api = new LocalApi();
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Provider.Script = async call =>
        {
            call.Delta("active");
            await stop.Task.WaitAsync(call.Token);
            return new("assistant", "done");
        };
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var events = new Events(client);
        var id = (await client.CreateAsync(cancellationToken: Token)).Id;
        var active = await client.SubmitAsync(id, "working", cancellationToken: Token);
        await events.NextAsync("message.delta");
        var receipt = api.Registry.Find(id, active.AdmissionId)!;
        try { await Resolve(api, receipt, "session_busy"); }
        finally { stop.TrySetResult(); }
        await events.NextAsync("message.complete");
        await Resolve(api, receipt, "stale_generation");
        Assert.Equal("completed", (await client.ReceiptAsync(active, Token)).Outcome);
        Assert.Equal(0L, Sql(api, "SELECT COUNT(*) FROM api_discard_proofs", true));
        Assert.Single(api.Provider.Calls);
    }

    [Fact]
    public async Task GenerationlessQueuePayloadLossIsNeverPresentedAsADiscardableExecution()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        string id = api.Registry.Create().Id;
        var lost = Queue(api, id, "not started");
        Sql(api, "DELETE FROM held_inputs");
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        await client.ResumeAsync(id, Token);
        var data = await client.RequestAsync("prompt.queue_snapshot", new { session_id = id }, Token);
        Assert.False(data.GetProperty("pending_complete").GetBoolean());
        var row = Assert.Single(data.GetProperty("pending").EnumerateArray());
        Assert.Equal("unknown", row.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("execution_generation").ValueKind);
        Assert.DoesNotContain("not started", data.GetRawText());
        await Assert.ThrowsAsync<InvalidDataException>(() => client.ReadDiscardAsync(id, Token));
        await Resolve(api, lost with { Generation = 1 }, "stale_generation");
        await Rejected("unknown_execution", () => client.SubmitAsync(id, "new", cancellationToken: Token));
        Assert.Throws<InvalidOperationException>(() => api.Registry.BeginTurn(id));
        Assert.Empty(api.Provider.Calls);
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("missing-row", false)]
    [InlineData("unindexed", false)]
    [InlineData("modified", false)]
    [InlineData("foreign-tail", false)]
    [InlineData("group", false)]
    public async Task LegacyClaimsNeedOneIndexedExactPromptAtTheCurrentTail(string scenario, bool accepted)
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        var root = Start(api, save: scenario != "missing-row");
        var id = root.SessionId;
        Sql(api, "DELETE FROM execution_roots");
        if (scenario == "unindexed") Sql(api, "DELETE FROM input_rows");
        if (scenario == "modified") Sql(api, "UPDATE messages SET content='other'", true);
        if (scenario == "foreign-tail") api.Host.Store.Append(id, new("user", "foreign"));
        if (scenario == "group") api.Registry.Transfer(Queue(api, id, "correction"), root.Generation);
        var before = api.Host.Store.VisibleActiveMessages(id);
        await api.StartAsync();
        if (accepted)
        {
            Assert.Equal("interrupted", (await Resolve(api, root)).GetProperty("outcome").GetString());
            Assert.Empty(api.Host.Store.VisibleActiveMessages(id));
            using var lease = api.Registry.BeginTurn(id);
        }
        else
        {
            await Resolve(api, root, "unknown_execution");
            Assert.Equal(before, api.Host.Store.VisibleActiveMessages(id));
            Assert.Throws<InvalidOperationException>(() => api.Registry.BeginTurn(id));
        }
        Assert.Equal(before, api.Host.Store.Messages(id));
        Assert.Empty(api.Provider.Calls);
    }

    [Fact]
    public async Task NewClaimBeforeAnyStoredInputCanBeAcknowledgedWhilePaused()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        var root = Start(api, save: false);
        var id = root.SessionId;
        Queue(api, id, "waiting");
        await api.StartAsync();
        api.Host.Pause.Engage("private reason");
        Assert.Equal("interrupted", (await Resolve(api, root)).GetProperty("outcome").GetString());
        Assert.Empty(api.Host.Store.Messages(id));
        Assert.True(api.Host.Pause.IsPaused);
        await using var client = await api.ConnectAsync();
        Assert.True((await client.ResumeAsync(id, Token)).QueueHeld);
        await Rejected("dispatch_paused", () => client.ResumeQueueAsync(id, Token));
        Assert.True(api.Host.Pause.Resume());
        Assert.True((await client.ResumeAsync(id, Token)).QueueHeld);
        Assert.Empty(api.Provider.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EarlierGenerationRequiresAProvenAdjacentStartAndCannotConsumeItsSuccessor(bool adjacent)
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        var root = Start(api);
        var id = root.SessionId;
        // An older owner could start another generation after a lost reply.
        api.Registry.Settle(root, "interrupted");
        var successor = api.Registry.Start(Queue(api, id, "successor"));
        Commit(api, successor, "successor");
        api.Host.Store.Append(id, new("assistant", "new answer"));
        Sql(api, $"UPDATE admissions SET status='unknown',outcome=NULL WHERE id='{root.AdmissionId}'");
        if (!adjacent) Sql(api, "DELETE FROM execution_roots WHERE generation=2");
        await api.StartAsync();
        if (adjacent)
        {
            Assert.Equal("interrupted", (await Resolve(api, root)).GetProperty("outcome").GetString());
            Assert.Equal(["successor", "new answer"], api.Host.Store.VisibleActiveMessages(id).Select(m => m.Content));
        }
        else await Resolve(api, root, "unknown_execution");
        Assert.Equal("unknown", api.Registry.Find(id, successor.AdmissionId)!.Status);
        Assert.Throws<InvalidOperationException>(() => api.Registry.BeginTurn(id));
        Assert.Equal("completed", (await Resolve(api, successor)).GetProperty("outcome").GetString());
        if (!adjacent) Assert.Throws<InvalidOperationException>(() => api.Registry.BeginTurn(id));
        Assert.Equal(["original", "successor", "new answer"], api.Host.Store.Messages(id).Select(m => m.Content));
        Assert.Empty(api.Provider.Calls);
    }

    [Fact]
    public async Task SavedImageWithNoInputCallbackUsesItsExactClaimAndNeverReplaysTheAttachment()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        var id = api.Registry.Create().Id;
        var image = new ChatAttachment("one.gif", "image/gif", "R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==");
        var input = new HeldInput("caption", [image]);
        var receipt = api.Registry.Start(api.Registry.Accept(id, Wire.Id(), "replacement-with-other-signature",
            input.Encode(), null), Wire.Digest(new { text = input.Text, images = input.Images }));
        api.Host.Store.Append(id, new("user", input.Text, Attachments: input.Images));
        await api.StartAsync();
        using var owner = new Socket();
        var mounted = await owner.Mount(api, id);
        Assert.DoesNotContain("caption", mounted.GetProperty("pending").GetRawText());
        Assert.Equal("interrupted", (await Resolve(api, receipt)).GetProperty("outcome").GetString());
        Assert.Equal(image, Assert.Single(Assert.Single(api.Host.Store.Messages(id)).Attachments!));
        Assert.Empty(api.Host.Store.VisibleActiveMessages(id));
        Assert.Empty(api.Provider.Calls);
    }

    [Fact]
    public async Task SameOwnerFailedReceiptKeepsTheNextInputHeldEvenWhenTheParentAnswerWasSaved()
    {
        await using var api = new LocalApi();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Provider.Script = async call =>
        {
            call.Delta("working");
            await release.Task.WaitAsync(call.Token);
            return new("assistant", "stored");
        };
        await api.StartAsync();
        await using var owner = await api.ConnectAsync();
        var events = new Events(owner);
        var id = (await owner.CreateAsync(cancellationToken: Token)).Id;
        var active = await owner.SubmitAsync(id, "first", cancellationToken: Token);
        await events.NextAsync("message.delta");
        var queued = await owner.SubmitAsync(id, "next", cancellationToken: Token);
        Sql(api, """
            CREATE TRIGGER reject_receipt BEFORE UPDATE OF status ON admissions
            WHEN OLD.status='started' BEGIN SELECT RAISE(FAIL,'test'); END;
            """);
        release.TrySetResult();
        await events.NextAsync("message.complete");
        var held = await events.NextAsync("session.info");
        Assert.True(held.QueueHeld);
        Assert.Equal(["unknown", "queued"], held.Pending!.Select(row => row.Status));
        await Rejected("unknown_execution", () => owner.SubmitAsync(id, "bypass", cancellationToken: Token));
        Sql(api, "DROP TRIGGER reject_receipt");
        var read = await owner.ReadDiscardAsync(id, Token);
        var result = await owner.ResolveUnknownAsync(read.Review(active.AdmissionId), Token);
        Assert.Equal("completed", result.Outcome);
        Assert.Null((await events.NextAsync("session.updated")).InterruptedSequence);
        await Rejected("queue_held", () => owner.SubmitAsync(id, "bypass", cancellationToken: Token));
        Assert.Single(api.Provider.Calls);
        Assert.Empty((await owner.ResumeAsync(id, Token)).InterruptedSequences);
        await owner.ResumeQueueAsync(id, Token);
        Assert.Equal(queued.AdmissionId, (await events.NextAsync("message.complete")).ReceiptId);
        Assert.Equal(2, api.Provider.Calls.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CommittedBoundaryIsReusedAfterAReceiptFailureWithoutReapplyingTheInterruption(bool restart)
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        var root = Start(api);
        var id = root.SessionId;
        api.Host.Store.Append(id, new("assistant", "interim", [new ToolCall("once", "write_file", "{}")]));
        await api.StartAsync();
        Sql(api, """
            CREATE TRIGGER reject_ack BEFORE INSERT ON resolved_admissions BEGIN SELECT RAISE(FAIL,'test'); END;
            """);
        await Resolve(api, root, "outcome_unknown");
        Assert.Empty(api.Host.Store.VisibleActiveMessages(id));
        Assert.Throws<InvalidOperationException>(() => api.Registry.BeginTurn(id));
        var interrupted = api.Host.Store.ExportJson(id);
        var revision = api.Registry.State(id).Revision;
        Sql(api, "DROP TRIGGER reject_ack");
        if (restart)
        {
            await api.StartAsync();
            Assert.Equal("interrupted", api.Registry.Find(id, root.AdmissionId)!.Outcome);
        }
        Assert.Equal("interrupted", (await Resolve(api, root)).GetProperty("outcome").GetString());
        Assert.Equal("interrupted", (await Resolve(api, root)).GetProperty("outcome").GetString());
        Assert.Equal(revision + 1, api.Registry.State(id).Revision);
        Assert.Equal(interrupted, api.Host.Store.ExportJson(id));
        Assert.Equal(1L, Sql(api, "SELECT COUNT(*) FROM api_discard_proofs", true));
        Assert.Equal(2L, Sql(api, "SELECT COUNT(*) FROM interrupted_messages", true));
        Assert.Empty(api.Provider.Calls);
    }
}
