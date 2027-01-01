using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed partial class MixtureTests
{
    [Theory]
    [InlineData("draft")]
    [InlineData("queue")]
    [InlineData("model")]
    [InlineData("workspace")]
    [InlineData("archive")]
    [InlineData("message")]
    [InlineData("provider")]
    [InlineData("prior mixture")]
    public void Reverted_changes_require_a_new_review(string mutation)
    {
        string id = Chat();
        _store.AppendBatch(id, [new("user", "question"), new("assistant", "reply")]);
        var old = Review(id);
        switch (mutation)
        {
            case "draft":
                _peer.SaveDraft(id, "changed");
                _peer.SaveDraft(id, "");
                break;
            case "queue":
                var held = _peer.EnqueueInput(id, "other", []);
                _peer.RemoveQueuedInput(id, held.Id);
                break;
            case "model":
                _peer.SetModel(id, "other");
                _peer.SetModel(id, "normal");
                break;
            case "workspace":
                _peer.SetWorkspace(id, "other");
                _peer.SetWorkspace(id, null);
                break;
            case "archive":
                _peer.Archive(id, true);
                _peer.Archive(id, false);
                break;
            case "message":
                Sql("UPDATE messages SET content='other' WHERE session_id=$id AND role='user'", id);
                Sql("UPDATE messages SET content='question' WHERE session_id=$id AND role='user'", id);
                break;
            case "provider":
                Sql("UPDATE session_routes SET destination='other' WHERE session_id=$id", id);
                Sql($"UPDATE session_routes SET destination='{_primary.Id}' WHERE session_id=$id", id);
                break;
            case "prior mixture":
                var lease = _store.StartMixture(Review(id), Token);
                Assert.True(_store.FinishMixture(lease, MixtureStatus.Declined, token: Token));
                break;
        }
        Assert.Throws<InvalidOperationException>(() => _store.StartMixture(old, Token));
        Assert.Equal(0, _peer.Usage().Requests);
        Assert.Equal(2, _peer.Messages(id).Count);
    }

    [Fact]
    public void A_pending_queue_or_new_transcript_blocks_dispatch_and_preserves_receipts()
    {
        string id = Chat();
        var run = _store.StartMixture(Review(id), Token);
        var call = _store.BeginMixtureRequest(run, 0, Token);
        var held = _peer.EnqueueInput(id, "next", []);
        Assert.True(_store.SettleMixtureRequest(call, true, new(3, 7)));
        Assert.Throws<InvalidOperationException>(() => _store.CheckMixture(run));
        Assert.Throws<InvalidOperationException>(() => _store.BeginMixtureRequest(run, 1, Token));
        Assert.Throws<InvalidOperationException>(() => Review(id));
        _peer.RemoveQueuedInput(id, held.Id);
        Assert.Throws<InvalidOperationException>(() => _store.CheckMixture(run));
        Assert.True(_store.FinishMixture(run, MixtureStatus.Failed, token: Token));
        var another = Ready(Review(id));
        _peer.AppendBatch(id, [new("user", "regular"), new("assistant", "prior")]);
        Assert.Throws<InvalidOperationException>(() => _store.FinishMixture(another, MixtureStatus.Completed, "late answer", Token));
        Assert.True(_store.FinishMixture(another, MixtureStatus.Failed, token: Token));
        Assert.Equal(4, _store.Usage().Requests);
        Assert.Equal(["regular", "prior"], _store.Messages(id).Select(row => row.Content));
    }

    [Fact]
    public void Receipts_survive_restart_without_transcript_or_reclaiming_execution_authority()
    {
        var run = _store.StartMixture(Review(), Token);
        var first = _store.BeginMixtureRequest(run, 0, Token);
        _store.Dispose();
        using var client = new SessionStore(Database, "work");
        var receipt = Assert.Single(client.Mixtures(run.SessionId));
        Assert.Equal(MixtureStatus.Incomplete, receipt.Status);
        Assert.Equal(MixtureRequestStatus.Unconfirmed, Assert.Single(receipt.Requests).Status);
        Assert.Equal(1, client.Usage().UnknownUsageRequests);
        Assert.False(client.SettleMixtureRequest(first, true, new(1, 1)));
        Assert.False(client.FinishMixture(run, MixtureStatus.Completed, "cannot recover", Token));
        Assert.Throws<InvalidOperationException>(() => client.BeginMixtureRequest(run, 1, Token));
        Assert.Empty(client.Messages(run.SessionId));
        Assert.Equal(1, client.Usage().Requests);
    }

    [Fact]
    public async Task Only_one_dispatch_and_settlement_win_races()
    {
        var run = _store.StartMixture(Review(), Token);
        var calls = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            try { return _store.BeginMixtureRequest(run, 0, Token); }
            catch (InvalidOperationException) { return null; }
        }, Token)));
        var winner = Assert.Single(calls.OfType<MixtureRequest>());
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            _store.SettleMixtureRequest(winner, true, new(5, 6, 1)), Token)));
        Assert.Single(results, accepted => accepted);
        Assert.True(_store.FinishMixture(run, MixtureStatus.Cancelled, token: Token));
        Assert.Equal(1, _peer.Usage().Requests);
        Assert.Equal(new TokenUsage(5, 6, 1), _peer.Usage().Totals);
    }

    [Fact]
    public void A_failed_final_insert_rolls_back_both_rows_and_preserves_accounting()
    {
        var run = Ready(Review());
        Sql("""
            CREATE TRIGGER reject_answer BEFORE INSERT ON messages WHEN new.role='assistant' BEGIN
                SELECT RAISE(ABORT,'write failure');
            END;
            """, run.SessionId);
        Assert.Throws<SqliteException>(() => _store.FinishMixture(run, MixtureStatus.Completed, "answer", Token));
        Assert.Empty(_peer.Messages(run.SessionId));
        Assert.Equal(3, _peer.Usage().Requests);
        Assert.True(_store.FinishMixture(run, MixtureStatus.Failed, token: Token));
        Assert.Equal(MixtureStatus.Failed, Assert.Single(_peer.Mixtures(run.SessionId)).Status);
    }

    [Fact]
    public void Cancelled_tokens_never_partially_admit_or_publish()
    {
        var cancelled = new CancellationToken(canceled: true);
        var first = Review();
        Assert.ThrowsAny<OperationCanceledException>(() => _store.StartMixture(first, cancelled));
        Assert.Empty(_peer.List());
        var run = Ready(Review());
        Assert.ThrowsAny<OperationCanceledException>(() => _store.FinishMixture(run, MixtureStatus.Completed, "reply", cancelled));
        Assert.True(_store.FinishMixture(run, MixtureStatus.Cancelled, token: Token));
        Assert.Empty(_peer.Messages(run.SessionId));
        Assert.Equal(3, _peer.Usage().Requests);
    }

    [Fact]
    public void Private_profile_and_safe_turn_boundaries_are_required()
    {
        string id = Chat();
        using var other = new SessionStore(Database, "elsewhere");
        Assert.Throws<KeyNotFoundException>(() => other.ReadMixture(id, null, null, _primary, "a", Targets(), Token));
        Assert.Throws<KeyNotFoundException>(() => other.Mixtures(id));
        Assert.Throws<KeyNotFoundException>(() => Review(_store.Create(apiManaged: true).Id));
        Assert.Throws<InvalidOperationException>(() => Review(_store.Create().Id));
        _peer.Append(id, new("user", "unfinished"));
        Assert.Throws<InvalidOperationException>(() => Review(id));
        _peer.Append(id, new("assistant", "", [new ToolCall("id", "tool", "{}")]));
        Assert.Throws<InvalidOperationException>(() => Review(id));
        _peer.Archive(id, true);
        Assert.Throws<InvalidOperationException>(() => Review(id));
    }

    [Theory]
    [InlineData("/run something")]
    [InlineData("[CONTEXT SUMMARY]: a literal question")]
    [InlineData("/moa -- /literal")]
    public void Retrying_or_editing_a_mixture_remains_marked_through_both_branch_paths(string prompt)
    {
        string id = Chat();
        _store.AppendBatch(id, [new("user", "ordinary"), new("assistant", "normal")]);
        var run = Ready(Review(id, prompt));
        Assert.True(_store.FinishMixture(run, MixtureStatus.Completed, "mixture answer", Token));
        var history = _store.Messages(id);
        Assert.False(_peer.IsMixturePrompt(id, history[0].Sequence));
        Assert.True(_peer.IsMixturePrompt(id, history[2].Sequence));
        Assert.Throws<InvalidOperationException>(() => _peer.IsMixturePrompt(id, history[1].Sequence));
        _store.Compact(id, history[1].Sequence, new("system", "compact"));
        var legacy = _store.Branch(id);
        var named = _store.BranchPrivate(id, null, "copy");
        var prefix = _store.BranchPrivate(id, history[1].Sequence, "only ordinary");
        Assert.False(_store.SelectPrompt(prefix.Id, -1, Token).IsMixture);
        foreach (var chat in new[] { id, legacy.Id, named.Id })
        {
            var selected = _peer.SelectPrompt(chat, -1, Token);
            Assert.Equal(2, selected.Total);
            Assert.True(selected.IsMixture);
            Assert.Equal(prompt, selected.Message.Content);
            Assert.Equal("/moa -- " + prompt, selected.EditText);
            Assert.True(_peer.IsMixturePrompt(chat, selected.Message.Sequence));
            var edit = _peer.BranchBefore(selected, prompt);
            Assert.Equal(selected.EditText, edit.Draft);
            Assert.False(_peer.SelectPrompt(edit.Id, -1, Token).IsMixture);
        }
        Assert.Empty(_peer.Mixtures(named.Id));
        Assert.Empty(_peer.Mixtures(legacy.Id));
        Assert.Equal(3, _peer.Usage().Requests);
        _store.Delete(id);
        Assert.True(_peer.SelectPrompt(named.Id, -1, Token).IsMixture);
    }
}
