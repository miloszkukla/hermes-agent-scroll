using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hermes.Core;
using Hermes.Gateway;
using Microsoft.Data.Sqlite;

namespace Hermes.SessionServer.Tests;

public sealed class RewindTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    static object Edit(string id, long target, long revision = 0, long generation = 0, string request = "undo") => new
    {
        session_id = id, request_id = request, operation = "rewind", payload = new { target_message_id = target },
        expected_revision = revision, expected_generation = generation
    };

    static Task<JsonElement> Mutate(GatewayClient client, object edit) => client.RequestAsync("session.mutate", edit, Token);

    static async Task Refused(GatewayClient client, object edit, string reason)
    {
        var error = await Assert.ThrowsAsync<GatewayRpcException>(() => Mutate(client, edit));
        Assert.Equal(reason, error.Message);
    }

    static object? RegistrySql(LocalApi api, string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(api.Host.Profile.Home, "api-sessions.db"), Pooling = false
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    [Fact]
    public async Task RewindKeepsTheChatAndExistingBranchesAndRemountsEveryObserverWithoutReplayingRemovedEvents()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        await using var watcher = await api.ConnectAsync();
        var runtime = await client.RequestAsync("runtime.describe", new { }, Token);
        Assert.Contains("dotnet-session-rewind-v1", runtime.GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()));
        var id = (await client.CreateAsync(cancellationToken: Token)).Id;
        var events = new Events(client);
        await client.SubmitAsync(id, "first", "one", Token);
        await events.NextAsync("message.complete");
        var original = await client.SubmitAsync(id, "unpublished text", "two", Token);
        await events.NextAsync("message.complete");
        var previous = await watcher.ResumeAsync(id, Token);
        var observer = new Events(watcher);
        var target = previous.Messages[2].Sequence;
        var branch = api.Registry.Branch(id);
        var edit = Edit(id, target, previous.Revision, previous.ExecutionGeneration);
        var result = await Mutate(client, edit);
        Assert.Equal(id, result.GetProperty("session_id").GetString());
        Assert.Equal("rewind", result.GetProperty("operation").GetString());
        Assert.Equal(2, result.GetProperty("rewound_count").GetInt32());
        Assert.Equal(previous.Messages[1].Sequence, result.GetProperty("new_head_id").GetInt64());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("replacement_message_id").ValueKind);
        var removed = result.GetProperty("target_message");
        Assert.Equal("user", removed.GetProperty("role").GetString());
        Assert.Equal("unpublished text", removed.GetProperty("content").GetString());
        Assert.Equal(target, removed.GetProperty("id").GetInt64());
        var snapshot = (await observer.NextAsync("session.snapshot")).Snapshot!;
        Assert.Equal(["first", "Hello world."], snapshot.Messages.Select(m => m.Content));
        Assert.Equal(previous.Revision + 1, snapshot.Revision);
        Assert.Equal(previous.ExecutionGeneration + 1, snapshot.ExecutionGeneration);
        Assert.NotEqual(previous.ReplayEpoch, snapshot.ReplayEpoch);
        Assert.Equal(4, (await client.ResumeAsync(branch.Id, Token)).Messages.Count);
        Assert.Throws<ArgumentException>(() => api.Registry.Branch(id, target));
        var old = await watcher.RequestAsync("session.events.since", new
        {
            session_id = id, last_sequence = 0, replay_epoch = previous.ReplayEpoch
        }, Token);
        Assert.True(old.GetProperty("snapshot_required").GetBoolean());
        Assert.Empty(old.GetProperty("events").EnumerateArray());
        var fresh = await watcher.RequestAsync("session.events.since", new
        {
            session_id = id, last_sequence = previous.LastSequence, replay_epoch = snapshot.ReplayEpoch
        }, Token);
        var updated = Assert.Single(fresh.GetProperty("events").EnumerateArray());
        Assert.Equal("session.updated", updated.GetProperty("type").GetString());
        Assert.DoesNotContain("unpublished text", fresh.GetRawText());
        Assert.DoesNotContain("target_message", fresh.GetRawText());
        var duplicate = await watcher.SubmitAsync(id, "unpublished text", "two", Token);
        Assert.Equal(original.AdmissionId, duplicate.AdmissionId);
        Assert.Equal("completed", duplicate.Outcome);
        Assert.Equal(1L, RegistrySql(api, "SELECT COUNT(*) FROM input_rows"));
        Assert.Equal(2, api.Provider.Calls.Count);
        await watcher.SubmitAsync(id, "new direction", "three", Token);
        await observer.NextAsync("message.complete");
        Assert.DoesNotContain(api.Provider.Calls.Last().Messages, m => m.Content == "unpublished text");
        Assert.Equal(result.GetRawText(), (await Mutate(watcher, edit)).GetRawText());
        var latest = await watcher.ResumeAsync(id, Token);
        Assert.Equal("new direction", latest.Messages[2].Content);
        Assert.Equal(snapshot.ExecutionGeneration + 1, latest.ExecutionGeneration);
        Assert.Equal(snapshot.ReplayEpoch, latest.ReplayEpoch);
        Assert.Equal(3, api.Provider.Calls.Count);
    }

    [Fact]
    public async Task RewindChecksProfileMountOwnershipWorkspaceRoleAndBothFencesBeforeWriting()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        var id = api.Registry.Create().Id;
        var foreign = api.Registry.Create().Id;
        var privateChat = api.Host.CreateChat("Private");
        var rows = api.Host.Store.AppendBatch(id, [new("user", "ok"), new("assistant", "other")]);
        var foreignRow = api.Host.Store.Append(foreign, new("user", "foreign"));
        var personal = api.Host.Store.Append(privateChat.Id, new("user", "private"));
        var target = rows[0].Sequence;
        await using (var client = await api.ConnectAsync())
        {
            await Refused(client, Edit(id, target), "not_attached");
            await Refused(client, Edit(privateChat.Id, personal.Sequence), "not_found");
            await client.ResumeAsync(id, Token);
            await Refused(client, new
            {
                session_id = id, request_id = "undo", operation = "rewind", profile = "elsewhere",
                expected_revision = 0, expected_generation = 0, payload = new { target_message_id = target }
            }, "profile_mismatch");
            foreach (var invalid in new[] { -1, 0, rows[1].Sequence, foreignRow.Sequence, personal.Sequence, long.MaxValue })
                await Refused(client, Edit(id, invalid), "invalid_params");
            await Refused(client, Edit(id, target, 1), "revision_conflict");
            await Refused(client, Edit(id, target, generation: 1), "generation_conflict");
            api.Registry.Update(id, null, null, true);
            await Refused(client, Edit(id, target, 1), "session_archived");
            api.Registry.Update(id, null, null, false);
            await Refused(client, Edit(id, target), "revision_conflict");
            using (var lease = api.Registry.BeginTurn(id))
            {
                await Refused(client, Edit(id, target, 2, 1), "session_busy");
                api.Registry.AdvanceTurn(id, lease);
                await Refused(client, Edit(id, target, 2, 2), "session_busy");
            }
            await Refused(client, Edit(id, target, 2, 1), "generation_conflict");
            Assert.Equal(rows, api.Host.Store.Messages(id));
            Assert.Single(api.Host.Store.Messages(foreign));
            Assert.Single(api.Host.Store.Messages(privateChat.Id));
            Assert.Equal(0L, RegistrySql(api, "SELECT COUNT(*) FROM edits"));
        }
        await api.StartAsync(enableWorkspace: true);
        await using var otherScope = await api.ConnectAsync();
        await Refused(otherScope, Edit(id, target, 2, 2), "not_found");
        Assert.Equal(rows, api.Host.Store.Messages(id));
    }

    [Fact]
    public async Task ReleasedExecutionLeaseAllowsRetryButMissingFieldsAndFutureOptionsNeverCommit()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var viewer = await api.ConnectAsync();
        var id = (await viewer.CreateAsync(cancellationToken: Token)).Id;
        var target = api.Host.Store.Append(id, new("user", "eligible")).Sequence;
        var payload = new { target_message_id = target };
        await Refused(viewer, new { session_id = id, request_id = "undo", operation = "rewind", payload, expected_revision = 0 }, "invalid_params");
        foreach (var bad in new object[] { new { target_message_id = "1" }, new { target_message_id = true },
            new { target_message_id = target, future = true }, new { target_message_id = target, preserve_compaction_handoff = "true" } })
            await Refused(viewer, new
            {
                session_id = id, request_id = "undo", operation = "rewind", payload = bad, expected_revision = 0, expected_generation = 0
            }, "invalid_params");
        var path = Path.Combine(api.Host.Profile.Home, "leases", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id))));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (File.Open(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
            await Refused(viewer, Edit(id, target), "session_busy");
        Assert.Single(api.Host.Store.Messages(id));
        var result = await Mutate(viewer, Edit(id, target));
        Assert.Equal(JsonValueKind.Null, result.GetProperty("new_head_id").ValueKind);
        Assert.Empty(api.Host.Store.Messages(id));
        await Refused(viewer, Edit(id, target, 1, 1), "request_conflict");
        await Refused(viewer, Edit(id, target, 1, 1, "other"), "invalid_params");
        Assert.Equal(1L, RegistrySql(api, "SELECT COUNT(*) FROM edits"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestartResolvesAnInterruptedRegistryCommitWithoutExecutingTheIntent(bool committed)
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        var id = api.Registry.Create().Id;
        var target = api.Host.Store.Append(id, new("user", "original prompt")).Sequence;
        var edit = Edit(id, target);
        await using (var first = await api.ConnectAsync())
        {
            await first.ResumeAsync(id, Token);
            // Fail at one of the two registry writes following transcript I/O.
            // The on-disk state is what a stopped owner would leave at that boundary.
            RegistrySql(api, committed
                ? "CREATE TRIGGER stop BEFORE UPDATE OF result ON edits BEGIN SELECT RAISE(ABORT,'stop'); END"
                : "CREATE TRIGGER stop BEFORE DELETE ON edits BEGIN SELECT RAISE(ABORT,'stop'); END");
            if (committed)
                await Refused(first, edit, "outcome_unknown");
            else
            {
                var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
                var leases = Directory.CreateDirectory(Path.Combine(api.Host.Profile.Home, "leases"));
                using var lease = File.Open(Path.Combine(leases.FullName, name), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
                await Refused(first, edit, "outcome_unknown");
            }
            Assert.Equal(1L, RegistrySql(api, "SELECT COUNT(*) FROM edits WHERE result IS NULL"));
            Assert.Equal(0L, RegistrySql(api, "SELECT revision+generation FROM api_sessions"));
            Assert.Null(api.Registry.Get(id));
            Assert.Empty(api.Registry.List());
            Assert.Throws<KeyNotFoundException>(() => api.Registry.BeginTurn(id));
            Assert.Equal(committed ? 0 : 1, api.Host.Store.Messages(id).Count);
            RegistrySql(api, "DROP TRIGGER stop");
        }

        await api.StartAsync();
        await using (var next = await api.ConnectAsync())
        {
            var snapshot = await next.ResumeAsync(id, Token);
            Assert.Equal(committed ? 1 : 0, snapshot.Revision);
            Assert.Equal(snapshot.Revision, snapshot.ExecutionGeneration);
            Assert.Equal(committed ? 0 : 1, snapshot.Messages.Count);
            Assert.Equal(0L, RegistrySql(api, "SELECT COUNT(*) FROM edits WHERE result IS NULL"));
            var result = await Mutate(next, edit);
            Assert.Equal(1, result.GetProperty("revision").GetInt64());
            Assert.Equal(1, result.GetProperty("execution_generation").GetInt64());
            Assert.Equal("original prompt", result.GetProperty("target_message").GetProperty("content").GetString());
            Assert.Empty(api.Host.Store.Messages(id));
            Assert.DoesNotContain("original prompt", Assert.IsType<string>(RegistrySql(api, "SELECT result FROM edits")));
            var fresh = api.Host.Store.Append(id, new("user", "later prompt"));
            Assert.True(fresh.Sequence > target);
            api.Registry.Update(id, "newer revision", null, null);
            using (api.Registry.BeginTurn(id))
                Assert.Equal(result.GetRawText(), (await Mutate(next, edit)).GetRawText());
            await Refused(next, Edit(id, fresh.Sequence), "request_conflict");
            var reordered = await Mutate(next, new
            {
                expected_generation = 0, profile = api.Host.Profile.Name, expected_revision = 0, request_id = "undo",
                operation = "rewind", session_id = id, payload = new { target_message_id = target }
            });
            Assert.Equal(result.GetRawText(), reordered.GetRawText());
        }
        await api.StartAsync();
        await using var last = await api.ConnectAsync();
        await Refused(last, edit, "not_attached");
        var current = await last.ResumeAsync(id, Token);
        Assert.Equal(2, current.Revision);
        Assert.Equal(2, current.ExecutionGeneration);
        Assert.Equal("later prompt", Assert.Single(current.Messages).Content);
        var retry = await Mutate(last, edit);
        Assert.Equal(1, retry.GetProperty("revision").GetInt64());
        var latest = await last.ResumeAsync(id, Token);
        Assert.Equal(current.ReplayEpoch, latest.ReplayEpoch);
        Assert.Equal(current.LastSequence, latest.LastSequence);
        Assert.Equal(current.Revision, latest.Revision);
        Assert.Equal(current.ExecutionGeneration, latest.ExecutionGeneration);
        Assert.Equal(1L, RegistrySql(api, "SELECT COUNT(*) FROM rewind_edits"));
        Assert.Empty(api.Provider.Calls);
    }

    [Fact]
    public async Task HeldAndAmbiguousAdmissionsSurviveRestartAndBlockRewind()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        api.Provider.Script = async call =>
        {
            call.Delta("waiting");
            await Task.Delay(Timeout.Infinite, call.Token);
            throw new InvalidOperationException();
        };
        var id = api.Registry.Create().Id;
        var target = api.Host.Store.Append(id, new("user", "original")).Sequence;
        var edit = Edit(id, target, generation: 1);
        GatewayReceipt queued;
        await using (var first = await api.ConnectAsync())
        {
            var events = new Events(first);
            await first.ResumeAsync(id, Token);
            await first.SubmitAsync(id, "running", cancellationToken: Token);
            await events.NextAsync("message.delta");
            await Refused(first, edit, "session_busy");
            queued = await first.SubmitAsync(id, "hold me", cancellationToken: Token);
            await first.InterruptAsync(id, true, Token);
            await events.NextAsync("message.complete");
            await Refused(first, edit, "session_busy");
        }
        await api.StartAsync();
        await using (var next = await api.ConnectAsync())
        {
            var state = await next.ResumeAsync(id, Token);
            Assert.True(state.QueueHeld);
            await Refused(next, edit, "session_busy");
            Assert.Equal("queued", (await next.ReceiptAsync(queued, Token)).Status);
            await next.CancelAsync(queued, Token);
            RegistrySql(api, "UPDATE admissions SET status='started' WHERE generation=1");
        }
        await api.StartAsync();
        await using var last = await api.ConnectAsync();
        Assert.Equal("unknown", Assert.Single((await last.ResumeAsync(id, Token)).Pending).Status);
        await Refused(last, edit, "unknown_execution");
        Assert.Equal("cancelled", (await last.ReceiptAsync(queued, Token)).Outcome);
        Assert.Equal("original", api.Host.Store.Messages(id)[0].Content);
        Assert.Equal(0L, RegistrySql(api, "SELECT COUNT(*) FROM edits"));
        Assert.Single(api.Provider.Calls);
    }

    [Fact]
    public async Task RestartNeverPublishesAReceiptOverNewerRegistryStateOrBlocksAnUnrelatedChat()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        var id = api.Registry.Create().Id;
        var target = api.Host.Store.Append(id, new("user", "old prompt")).Sequence;
        var edit = Edit(id, target);
        await using (var first = await api.ConnectAsync())
        {
            await first.ResumeAsync(id, Token);
            RegistrySql(api, "CREATE TRIGGER stop BEFORE UPDATE OF result ON edits BEGIN SELECT RAISE(ABORT,'stop'); END");
            await Refused(first, edit, "outcome_unknown");
            RegistrySql(api, "DROP TRIGGER stop; UPDATE api_sessions SET generation=9");
        }
        var unrelated = api.Registry.Create().Id;
        await api.StartAsync();
        await using var next = await api.ConnectAsync();
        await Refused(next, edit, "not_found");
        Assert.Null(api.Registry.Get(id));
        Assert.Equal(unrelated, Assert.Single(api.Registry.List()).Id);
        Assert.Equal(unrelated, (await next.ResumeAsync(unrelated, Token)).Id);
        Assert.Equal(9L, RegistrySql(api, "SELECT MAX(generation) FROM api_sessions"));
        Assert.Equal(1L, RegistrySql(api, "SELECT COUNT(*) FROM edits WHERE result IS NULL"));
        Assert.Empty(api.Provider.Calls);
    }

    [Fact]
    public async Task CompactionAndImagesRejectIneligibleTargetsAndPreserveTheEarlierHandoffAndCursorBoundaries()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        var id = api.Registry.Create().Id;
        var image = new ChatAttachment("one.gif", "image/gif", "R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==");
        var rows = api.Host.Store.AppendBatch(id, [
            new("system", "private prefix"), new("user", "first"), new("assistant", "first answer"),
            new("user", "caption", Attachments: [image]), new("assistant", "second answer"),
            new("user", "third"), new("assistant", "third answer")
        ]);
        api.Host.Store.Compact(id, rows[2].Sequence, new("system", "hidden summary"));
        await using var viewer = await api.ConnectAsync();
        var inline = await viewer.RequestAsync("session.resume", new { session_id = id }, Token);
        Assert.True(inline.GetProperty("messages")[0].GetProperty("compacted").GetBoolean());
        Assert.Equal(1, inline.GetProperty("messages")[2].GetProperty("attachment_count").GetInt32());
        Assert.Equal(6, (await viewer.ResumeAsync(id, Token)).Messages.Count);
        Assert.Equal("third", Assert.Single(await viewer.PrepareRewindsAsync(id, Token)).Text);
        var omitted = await viewer.RequestAsync("session.resume", new { session_id = id, omit_messages = true }, Token);
        var cursor = omitted.GetProperty("transcript_cursor").GetString();
        await Refused(viewer, Edit(id, rows[1].Sequence), "invalid_params");
        await Refused(viewer, Edit(id, rows[3].Sequence), "invalid_params");
        var result = await Mutate(viewer, new
        {
            session_id = id, request_id = "undo", operation = "rewind", expected_revision = 0, expected_generation = 0,
            payload = new { preserve_compaction_handoff = true, target_message_id = rows[5].Sequence }
        });
        Assert.Equal(rows[4].Sequence, result.GetProperty("new_head_id").GetInt64());
        var reset = await viewer.RequestAsync("session.transcript", new { session_id = id, order = "latest", cursor }, Token);
        Assert.True(reset.GetProperty("reset").GetBoolean());
        Assert.DoesNotContain("hidden summary", reset.GetRawText());
        Assert.DoesNotContain("third", reset.GetRawText());
        Assert.Equal(4, reset.GetProperty("rows").GetArrayLength());
        Assert.Contains(api.Host.Store.ActiveMessages(id), m => m.Content == "hidden summary");
    }

    [Fact]
    public async Task TypedWorkspaceRewindRemovesToolExchangesAndReloadsOnlyTheRetainedPlan()
    {
        await using var api = new LocalApi();
        await api.StartAsync(enableWorkspace: true);
        api.Provider.Script = call => Task.FromResult(call.Messages[^1].Role == "tool"
            ? new ChatMessage("assistant", "Saved")
            : new ChatMessage("assistant", "", [new ToolCall("plan-" + call.Messages[^1].Content, "todo_list",
                call.Messages[^1].Content == "clear" ? """{"todos":[]}""" :
                """{"todos":[{"id":"a","content":"Review","status":"in_progress"}]}""")]));
        await using var viewer = await api.ConnectAsync();
        var id = (await viewer.CreateAsync(cancellationToken: Token)).Id;
        var events = new Events(viewer);
        await viewer.SubmitAsync(id, "plan", cancellationToken: Token);
        await events.NextAsync("message.complete");
        await viewer.SubmitAsync(id, "clear", cancellationToken: Token);
        await events.NextAsync("message.complete");
        Assert.Empty((await viewer.ResumeAsync(id, Token)).TodoState!.Todos);
        var options = await viewer.PrepareRewindsAsync(id, Token);
        Assert.Equal(["clear", "plan"], options.Select(o => o.Text));
        var result = await viewer.RewindAsync(options[0], Token);
        Assert.Equal("clear", result.Text);
        Assert.Equal(4, result.RewoundCount);
        Assert.Equal(4, result.Snapshot.Messages.Count);
        Assert.Equal("Review", Assert.Single(result.Snapshot.TodoState!.Todos).Content);
        Assert.Equal(1, result.Snapshot.TodoState.Revision);
        var last = await viewer.PrepareRewindAsync(id, cancellationToken: Token);
        var empty = await viewer.RewindAsync(last!, Token);
        Assert.Equal("plan", empty.Text);
        Assert.Empty(empty.Snapshot.Messages);
        Assert.Null(empty.Snapshot.TodoState);
        Assert.Null(viewer.PendingRewind(id));
        Assert.Equal(4, api.Provider.Calls.Count);
    }

    [Fact]
    public async Task TwoViewersCanRepeatOneRequestButCannotRaceDifferentCutsPastOneRevision()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var left = await api.ConnectAsync();
        await using var right = await api.ConnectAsync();
        var id = api.Registry.Create().Id;
        var rows = api.Host.Store.AppendBatch(id, [
            new("user", "first"), new("assistant", "1"), new("user", "second"), new("assistant", "2"),
            new("user", "third"), new("assistant", "3")
        ]);
        await Task.WhenAll(left.ResumeAsync(id, Token), right.ResumeAsync(id, Token));
        var edit = Edit(id, rows[4].Sequence);
        var same = await Task.WhenAll(Mutate(left, edit), Mutate(right, edit));
        Assert.Equal(same[0].GetRawText(), same[1].GetRawText());
        Assert.Equal(4, api.Host.Store.Messages(id).Count);
        Assert.Equal(1L, RegistrySql(api, "SELECT COUNT(*) FROM rewind_edits"));

        async Task<string> Attempt(GatewayClient viewer, long row, string request)
        {
            try
            {
                var result = await Mutate(viewer, Edit(id, row, 1, 1, request));
                return result.GetProperty("target_message").GetProperty("content").GetString()!;
            }
            catch (GatewayRpcException error) { return error.Message; }
        }
        var competing = await Task.WhenAll(Attempt(left, rows[0].Sequence, "a"), Attempt(right, rows[2].Sequence, "b"));
        Assert.Contains("revision_conflict", competing);
        var winner = Assert.Single(competing, text => text is "first" or "second");
        Assert.Equal(winner == "first" ? 0 : 2, api.Host.Store.Messages(id).Count);
        Assert.Equal(2L, RegistrySql(api, "SELECT COUNT(DISTINCT operation_id) FROM rewind_edits"));
        var final = await left.ResumeAsync(id, Token);
        Assert.Equal(2, final.Revision);
        Assert.Equal(2, final.ExecutionGeneration);
        Assert.Equal(2, final.LastSequence);
    }

    [Fact]
    public async Task LostSocketReplyCanBeRetrievedOnlyAfterAnAuthorizedRemount()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        var chat = api.Registry.Create();
        var row = api.Host.Store.Append(chat.Id, new("user", "discarded reply"));
        var edit = Edit(chat.Id, row.Sequence);
        await using var watcher = await api.ConnectAsync();
        await watcher.ResumeAsync(chat.Id, Token);
        var observed = new Events(watcher);
        var grant = await GatewayClient.GetNativeGrantAsync(api.Origin, LocalApi.Token, Token);
        using (var socket = new ClientWebSocket())
        {
            socket.Options.AddSubProtocol("hermes-gateway-v1");
            socket.Options.AddSubProtocol("hermes-gateway-ticket." + grant.GetProperty("ticket").GetString());
            await socket.ConnectAsync(new Uri(grant.GetProperty("url").GetString()!), Token);
            async Task Send(int id, string method, object parameters) => await socket.SendAsync(
                JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id, method, @params = parameters }),
                WebSocketMessageType.Text, true, Token);
            await Send(1, "session.resume", new { session_id = chat.Id });
            await Send(2, "session.mutate", edit);
            Assert.Empty((await observed.NextAsync("session.snapshot")).Snapshot!.Messages);
            socket.Abort();
        }
        await using var retry = await api.ConnectAsync();
        await Refused(retry, edit, "not_attached");
        var before = await retry.ResumeAsync(chat.Id, Token);
        var result = await Mutate(retry, edit);
        Assert.Equal("discarded reply", result.GetProperty("target_message").GetProperty("content").GetString());
        var after = await retry.ResumeAsync(chat.Id, Token);
        Assert.Equal(before.LastSequence, after.LastSequence);
        Assert.Equal(before.Revision, after.Revision);
        Assert.Equal(before.ExecutionGeneration, after.ExecutionGeneration);
        api.Registry.Delete(chat.Id);
        await Refused(retry, edit, "not_found");
        Assert.Equal(0L, RegistrySql(api, "SELECT COUNT(*) FROM rewind_edits"));
    }
}
