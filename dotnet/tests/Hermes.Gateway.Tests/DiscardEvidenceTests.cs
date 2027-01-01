using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Hermes.Gateway.Tests;

public sealed partial class DiscardTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReconcileReadsOnlyTheReviewedGroupAndVerifiesEachOriginalReceipt(bool native)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client, native);
        var review = (await Read(peer, client, native)).Review("selected");
        await Assert.ThrowsAsync<ArgumentException>(() => client.ReadDiscardReceiptAsync(review, "other-group", Token));
        await Assert.ThrowsAsync<ArgumentException>(() => client.ReadDiscardReceiptAsync(review, "waiting", Token));
        await Assert.ThrowsAsync<ArgumentException>(() => client.ReadDiscardReceiptAsync(review, "First", Token));
        var strict = client.ReadDiscardReceiptAsync(review, "first", Token, sameMountOnly: true);
        var pendingQuery = await peer.RequestAsync("prompt.receipt");
        await Mount(peer, client);
        var matching = Receipt();
        matching["admission_id"] = "first";
        matching["sequence"] = 11;
        await peer.ResultAsync(pendingQuery, matching);
        await Assert.ThrowsAsync<InvalidOperationException>(() => strict);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.ReadDiscardReceiptAsync(review, "first", Token, sameMountOnly: true));
        var read = client.ReadDiscardReceiptAsync(review, "first", Token);
        var query = await peer.RequestAsync("prompt.receipt");
        Assert.Equal("chat", query.Params.String("session_id"));
        Assert.Equal("first", query.Params.String("admission_id"));
        Assert.Equal(2, query.Params.EnumerateObject().Count());
        var first = Receipt();
        first["admission_id"] = "first";
        first["sequence"] = 11;
        first["status"] = "unknown";
        first["outcome"] = null;
        await peer.ResultAsync(query, first);
        var unknown = await read;
        Assert.Equal("unknown", unknown.Status);
        Assert.Equal("input-first", unknown.SubmissionId);
        Assert.Equal(6, unknown.ExecutionGeneration);
        var check = client.ReadDiscardReceiptAsync(review, "selected", Token);
        await peer.ResultAsync(await peer.RequestAsync("prompt.receipt"), Receipt("completed"));
        Assert.Equal("completed", (await check).Outcome);
        foreach (var field in new[] { "sequence", "authority_epoch", "execution_generation", "admission_id" })
        {
            var mismatch = client.ReadDiscardReceiptAsync(review, "first", Token);
            var modified = first.DeepClone();
            modified[field] = field == "admission_id" ? JsonValue.Create("selected") : JsonValue.Create(12);
            await peer.ResultAsync(await peer.RequestAsync("prompt.receipt"), modified);
            await Assert.ThrowsAsync<InvalidDataException>(() => mismatch);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ResolveUnknownAsync(review, Token));
        await Ping(peer, client);
    }

    static object[] MarkedRows(int start) =>
    [
        new { row_kind = "message", row_id = start, role = "user", text = "lost", interrupted = true,
            display_metadata = new { submission_id = "submission-" + start } },
        new { row_kind = "message", row_id = start + 1, role = "assistant", text = "answer", interrupted = true },
        new { row_kind = "message", row_id = start + 2, role = "user", text = "hidden", interrupted = true, display_kind = "hidden" },
        new { row_kind = "message", row_id = start + 3, role = "user", text = "retry", interrupted = false },
        new { row_kind = "message", row_id = start + 4, role = "user", text = "later", interrupted = "true" }
    ];

    [Theory]
    [InlineData("inline")]
    [InlineData("history")]
    [InlineData("recent")]
    public async Task OnlyVisibleMarkedUserRowsCarryInterruptionAcrossSnapshotAndPaging(string mode)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var open = client.ConnectAsync(server.Endpoint, "markers", Token);
        var peer = await server.HandshakeAsync("markers", queueUpdates: true, discard: true, transcriptPaging: true);
        await open;
        bool recent = mode == "recent";
        var resumed = recent ? client.ResumeRecentAsync("chat", 5, Token) : client.ResumeAsync("chat", Token);
        var call = await peer.RequestAsync("session.resume");
        var rows = MarkedRows(10);
        await peer.ResultAsync(call, new
        {
            session_id = "chat", stored_session_id = "chat", subscription_id = "mount", authority_epoch = 5,
            replay_epoch = "replay", last_sequence = 0, execution_generation = 8, revision = 4, running = false,
            messages_omitted = mode != "inline", message_count = rows.Length, messages = mode == "inline" ? rows : [],
            info = new { profile_id = "default", source = "gui" }
        });
        if (mode != "inline")
            await peer.ResultAsync(await peer.RequestAsync("session.transcript"),
                new { session_id = "chat", rows, next_cursor = recent ? "older" : null, reset = false });
        var snapshot = await resumed;
        Assert.Equal(10, Assert.Single(snapshot.InterruptedSequences));
        Assert.Equal("submission-10", snapshot.SubmissionIds[10]);
        Assert.Equal(4, snapshot.Messages.Count);
        Assert.All(snapshot.Messages, row => Assert.False(row.IsError));
        if (recent)
        {
            var read = client.ReadOlderAsync(snapshot.OlderCursor!, Token);
            await peer.ResultAsync(await peer.RequestAsync("session.transcript"),
                new { session_id = "chat", rows = MarkedRows(1), reset = false, next_cursor = (string?)null });
            var older = await read;
            Assert.Equal(1, Assert.Single(older.InterruptedSequences));
            Assert.Equal("submission-1", older.SubmissionIds[1]);
            Assert.Equal(10, Assert.Single(snapshot.InterruptedSequences));
        }
    }

    [Fact]
    public async Task OnlyMatchingSequencedResolutionEventsExposeTheAffectedUserRow()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client, true);
        var events = Channel.CreateUnbounded<GatewayEvent>();
        client.Received += item => events.Writer.TryWrite(item);
        async Task Publish(int sequence, int? row, string target = "chat", int generation = 8, int revision = 5)
        {
            await peer.EventAsync(new
            {
                session_id = "chat", type = "session.updated", replay_epoch = "replay", seq = sequence, execution_generation = 8,
                payload = new { session_id = target, operation = "resolve_unknown", execution_generation = generation,
                    revision, interrupted_row_id = row }
            });
        }
        await Publish(1, 21, "foreign");
        await Publish(2, 22, generation: 9);
        await Publish(3, 23, revision: 3);
        await Publish(4, 24);
        await Publish(5, null);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var interrupted = await events.Reader.ReadAsync(timeout.Token);
        Assert.Equal(4, interrupted.Sequence);
        Assert.Equal(24, interrupted.InterruptedSequence);
        var completed = await events.Reader.ReadAsync(timeout.Token);
        Assert.Equal(5, completed.Sequence);
        Assert.Null(completed.InterruptedSequence);
    }
}
