using System.Collections;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed class QueueOrderTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesQueueOrder-");
    private readonly SessionStore _store;
    private readonly SessionStore _peer;
    private readonly string _id;
    private readonly string[] _review;
    private static readonly ChatAttachment Photo = new("A<&>🗺.png", "image/png", "AA+/");
    private static readonly ChatAttachment Document = new("notes.md", "text/markdown", "YQ==");
    private string Database => Path.Combine(_root.FullName, "conversations.db");
    private string[] Order => _store.QueuedInputs(_id).Select(item => item.Id).ToArray();

    public QueueOrderTests()
    {
        _store = new SessionStore(Database);
        _peer = new SessionStore(Database);
        _id = _store.Create("Chat", "workspace", "model").Id;
        _review =
        [
            _store.EnqueueInput(_id, "first", [Photo, Document], expectedOrder: []).Id,
            _store.EnqueueInput(_id, "second", [Photo]).Id,
            _store.EnqueueInput(_id, "third", []).Id
        ];
    }

    public void Dispose()
    {
        _peer.Dispose();
        _store.Dispose();
        _root.Delete(true);
    }

    private object? Execute(string sql, string? id = null)
    {
        using var db = new SqliteConnection($"Data Source={Database};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$input", id ?? "");
        return command.ExecuteScalar();
    }

    [Fact]
    public void MovingAndEditingPreserveOriginalPayloadOrderAndAppendToTheNewTail()
    {
        var (a, b, c) = (_review[0], _review[1], _review[2]);
        const string payload = "SELECT seq||':'||hex(attachments)||':'||hex(names) FROM queued_inputs WHERE id=$input";
        var before = Assert.IsType<string>(Execute(payload, a));
        _store.MoveQueuedInput(_id, a, 2, _review);
        Assert.Equal([b, c, a], Order);
        _peer.MoveQueuedInput(_id, a, 1, [b, c, a]);
        Assert.Equal([b, a, c], Order);
        _peer.PrioritizeInput(_id, c, [b, a, c]);
        Assert.Equal([c, b, a], Order);
        _peer.MoveQueuedInput(_id, b, 1, [c, b, a]);
        Assert.Equal([c, b, a], Order);
        var next = _store.EditQueuedInput(_id, a, "", [c, b, a]);
        Assert.NotEqual(a, next);
        Assert.Equal(before, Execute(payload, next));
        Assert.Null(Execute(payload, a));
        Assert.Equal([c, b, next], Order);
        var tail = _store.EnqueueInput(_id, "fourth", [], expectedOrder: Order);
        using var reopened = new SessionStore(Database);
        Assert.Equal([c, b, next, tail.Id], reopened.QueuedInputs(_id).Select(item => item.Id));
        var input = reopened.QueuedMessage(_id, next, Order);
        Assert.Equal("", input.Content);
        Assert.Equal([Photo, Document], input.Attachments);
        Assert.Equal([Photo.Name, Document.Name], reopened.QueuedInputs(_id)[2].FileNames);
        var evenUnchangedText = reopened.EditQueuedInput(_id, next, "", Order);
        Assert.NotEqual(next, evenUnchangedText);
        Assert.Equal(before, Execute(payload, evenUnchangedText));
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("move")]
    [InlineData("remove")]
    [InlineData("add")]
    public void EveryReviewedOperationRejectsAnUnseenTailChangeEvenWithTheSameHead(string change)
    {
        string head = _review[0];
        var message = _store.QueuedMessage(_id, head, _review);
        var claim = new QueueClaim(head, "model", "workspace", _review);
        _store.SaveDraft(_id, "draft");
        switch (change)
        {
            case "edit": _peer.EditQueuedInput(_id, _review[1], "revised", _review); break;
            case "move": _peer.MoveQueuedInput(_id, _review[1], 2, _review); break;
            case "remove": _peer.RemoveQueuedInput(_id, _review[1], _review); break;
            case "add": _peer.EnqueueInput(_id, "new", [], expectedOrder: _review); break;
        }
        var actual = Order;
        Assert.Equal(head, actual[0]);
        Assert.False(claim.Matches(_store.QueuedInputs(_id)));
        Assert.Throws<InvalidOperationException>(() => _store.QueuedMessage(_id, head, _review));
        Assert.Throws<InvalidOperationException>(() => _store.EditQueuedInput(_id, head, "bad", _review));
        Assert.Throws<InvalidOperationException>(() => _store.MoveQueuedInput(_id, head, 0, _review));
        Assert.Throws<InvalidOperationException>(() => _store.PrioritizeInput(_id, head, _review));
        Assert.Throws<InvalidOperationException>(() => _store.RemoveQueuedInput(_id, head, _review));
        Assert.Throws<InvalidOperationException>(() => _store.ClearQueuedInputs(_id, _review));
        Assert.Throws<InvalidOperationException>(() => _store.EnqueueInput(_id, "extra", [], "draft", _review));
        Assert.Throws<InvalidOperationException>(() => _store.AppendBatch(_id, [message], claim));
        Assert.Empty(_store.Messages(_id));
        Assert.Equal("draft", _store.Get(_id)!.Draft);
        Assert.Equal(actual, Order);
        Assert.Equal([Photo, Document], _store.QueuedMessage(_id, head, actual).Attachments);
    }

    [Fact]
    public void ClaimsFreezeTheCompleteReviewAndConsumeOneAuthorizedHeadPerCommit()
    {
        string[] ids = Order;
        var first = new QueueClaim(ids[0], "model", "workspace", ids);
        Array.Reverse(ids);
        var queue = _store.QueuedInputs(_id);
        Assert.Equal(_review, first.ExpectedOrder);
        Assert.Throws<NotSupportedException>(() => ((IList<string>)first.ExpectedOrder).Clear());
        Assert.True(first.Matches(queue));
        Assert.False(first.Matches(queue.Reverse().ToArray()));
        Assert.False(new QueueClaim(_review[1], "model", "workspace", _review).Matches(queue));
        Assert.False(new QueueClaim(_review[0], "model", "workspace", []).Matches(queue));
        var legacy = new QueueClaim(_review[0], "model", "workspace");
        Assert.False(legacy.Matches(queue));
        var message = _store.QueuedMessage(_id, first.InputId, first.ExpectedOrder);
        Assert.Throws<InvalidOperationException>(() => _store.AppendBatch(_id, [message], legacy));
        Assert.Throws<InvalidOperationException>(() => _store.AppendBatch(_id, [message with
        {
            Attachments = [Photo with { DataBase64 = "AAAA" }, Document]
        }], first));
        Assert.Throws<InvalidOperationException>(() => _store.AppendBatch(_id, [message with { Reasoning = "extra" }], first));

        _store.AppendBatch(_id, [new("system", "start"), message], first);
        Assert.Equal(_review[1..], Order);
        Assert.Equal([Photo, Document], _peer.Messages(_id)[1].Attachments);
        Assert.Throws<InvalidOperationException>(() => _peer.AppendBatch(_id, [message], first));
        _store.AppendBatch(_id, [_store.QueuedMessage(_id, _review[1])],
            new QueueClaim(_review[1], "model", "workspace", _review[1..]));
        _peer.AppendBatch(_id, [_store.QueuedMessage(_id, _review[2])],
            new QueueClaim(_review[2], "model", "workspace"));
        Assert.Empty(Order);
        Assert.Equal(["start", "first", "second", "third"], _store.Messages(_id).Select(row => row.Content));
    }

    [Fact]
    public void InvalidMovesAndEmptyEditsCannotDamageTheQueue()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.MoveQueuedInput(_id, _review[1], -1, _review));
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.MoveQueuedInput(_id, _review[1], 3, _review));
        Assert.Throws<InvalidOperationException>(() => _store.MoveQueuedInput(_id, "unknown", 1, _review));
        Assert.Throws<InvalidOperationException>(() => _store.ClearQueuedInputs(_id, [_review[0], _review[0], _review[2]]));
        Assert.Throws<ArgumentException>(() => _store.EditQueuedInput(_id, _review[2], " ", _review));
        Assert.Equal(_review, Order);

        Execute("UPDATE queued_inputs SET priority=-9223372036854775808 WHERE id=$input", _review[0]);
        _store.PrioritizeInput(_id, _review[2], _review);
        Assert.Equal([_review[2], _review[0], _review[1]], Order);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void QueuedTitleCommitsOnlyWithItsReviewedFirstMessage(bool peerRenames)
    {
        _store.Rename(_id, "New chat");
        var claim = new QueueClaim(_review[0], "model", "workspace", _review);
        var input = _store.QueuedMessage(_id, claim.InputId, _review);
        void Send() => _store.AppendBatch(_id, [new("system", "start"), input], claim, null, "first");
        Execute("""
            CREATE TRIGGER reject_prompt BEFORE INSERT ON messages
            WHEN new.role='user' BEGIN SELECT RAISE(ABORT,'synthetic'); END;
            """);
        Assert.Throws<SqliteException>(Send);
        Assert.Equal("New chat", _peer.Get(_id)!.Title);
        Assert.Equal(_review, Order);
        Assert.Empty(_peer.Messages(_id));
        Execute("DROP TRIGGER reject_prompt");
        if (peerRenames) _peer.Rename(_id, "operator title");
        Send();
        Assert.Equal(peerRenames ? "operator title" : "first", _peer.Get(_id)!.Title);
        Assert.Equal(_review[1..], Order);
        Assert.Equal([Photo, Document], _peer.Messages(_id)[1].Attachments);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReorderedApprovalCannotFollowAPeerToAnotherWorkspaceOrModel(bool changeWorkspace)
    {
        _store.MoveQueuedInput(_id, _review[1], 0, _review);
        var approved = Order;
        var claim = new QueueClaim(approved[0], "model", "workspace", approved);
        var input = _store.QueuedMessage(_id, claim.InputId, approved);
        if (changeWorkspace) _peer.SetWorkspace(_id, "elsewhere");
        else _peer.SetModel(_id, "another-model");
        Assert.True(claim.Matches(_store.QueuedInputs(_id)));
        Assert.Throws<InvalidOperationException>(() => _store.AppendBatch(_id, [input], claim));
        Assert.Empty(_store.Messages(_id));
        Assert.Equal(approved, Order);
        Assert.Equal([Photo], _peer.QueuedMessage(_id, claim.InputId, approved).Attachments);
    }

    [Fact]
    public void AFailureMidMoveOrClearRollsBackAllPriorRows()
    {
        Execute("""
            CREATE TRIGGER reject_move BEFORE UPDATE OF priority ON queued_inputs
            WHEN old.content='second' BEGIN SELECT RAISE(ABORT,'synthetic'); END;
            CREATE TRIGGER reject_clear BEFORE DELETE ON queued_inputs
            WHEN old.content='third' BEGIN SELECT RAISE(ABORT,'synthetic'); END;
            """);
        Assert.Throws<SqliteException>(() => _store.MoveQueuedInput(_id, _review[2], 0, _review));
        Assert.Equal(0L, Execute("SELECT count(*) FROM queued_inputs WHERE priority<>0"));
        Assert.Throws<SqliteException>(() => _store.ClearQueuedInputs(_id, _review));
        Assert.Equal(_review, Order);
        Assert.Equal([Photo, Document], _store.QueuedMessage(_id, _review[0]).Attachments);
    }

    [Fact]
    public void ClearAndMoveRespectPrivateChatProfileAndArchiveBoundaries()
    {
        using var other = new SessionStore(Database, "other");
        Assert.Throws<KeyNotFoundException>(() => other.ClearQueuedInputs(_id, _review));
        Assert.Throws<KeyNotFoundException>(() => other.MoveQueuedInput(_id, _review[0], 1, _review));
        var sibling = _store.Create().Id;
        _store.EnqueueInput(sibling, "sibling", []);
        Assert.Throws<InvalidOperationException>(() => _store.ClearQueuedInputs(sibling, _review));
        var shared = _store.Create(apiManaged: true).Id;
        Assert.Throws<InvalidOperationException>(() => _store.ClearQueuedInputs(shared, []));
        Assert.Throws<InvalidOperationException>(() => _store.MoveQueuedInput(shared, _review[0], 0, []));
        _store.SaveDraft(_id, "independent draft");
        _store.Archive(_id, true);
        Assert.Equal(3, _store.ClearQueuedInputs(_id, _review));
        Assert.Empty(Order);
        Assert.Equal(0, _peer.ClearQueuedInputs(_id, []));
        Assert.Equal("independent draft", _store.Get(_id)!.Draft);
        Assert.Equal("sibling", Assert.Single(_store.QueuedInputs(sibling)).Text);
    }

    [Fact]
    public async Task CompetingMoveAndConsumeCannotBothUseTheSameReview()
    {
        var claim = new QueueClaim(_review[0], "model", "workspace", _review);
        var message = _store.QueuedMessage(_id, claim.InputId, _review);
        var token = TestContext.Current.CancellationToken;
        static bool Try(Action operation)
        {
            try { operation(); return true; }
            catch (InvalidOperationException) { return false; }
        }
        var results = await Task.WhenAll(
            Task.Run(() => Try(() => _store.AppendBatch(_id, [message], claim)), token),
            Task.Run(() => Try(() => _peer.MoveQueuedInput(_id, _review[2], 1, _review)), token));
        Assert.Single(results, completed => completed);
        if (results[0])
        {
            Assert.Equal(_review[1..], Order);
            Assert.Equal([Photo, Document], Assert.Single(_store.Messages(_id)).Attachments);
        }
        else
        {
            Assert.Equal([_review[0], _review[2], _review[1]], Order);
            Assert.Empty(_store.Messages(_id));
        }
    }

    [Fact]
    public void ConsumptionUsesTheSameCapturedPayloadItCompared()
    {
        var input = _store.QueuedMessage(_id, _review[0], _review);
        var claim = new QueueClaim(_review[0], "model", "workspace", _review);
        _store.AppendBatch(_id, new ChangingInput(input), claim);
        var saved = Assert.Single(_store.Messages(_id));
        Assert.Equal(input.Content, saved.Content);
        Assert.Equal(input.Attachments, saved.Attachments);
    }

    private sealed class ChangingInput(ChatMessage approved) : IReadOnlyList<ChatMessage>
    {
        private int _reads;
        public int Count => 1;
        public ChatMessage this[int index] => ++_reads == 1 ? approved : approved with { Content = "different", Attachments = [] };
        public IEnumerator<ChatMessage> GetEnumerator() { yield return this[0]; }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
