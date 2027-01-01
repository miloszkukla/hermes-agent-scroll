using Hermes.Core;

namespace Hermes.Storage.Tests;

public sealed partial class GoalDraftReceiptTests
{
    [Theory]
    [InlineData("queue")]
    [InlineData("queue-reversed")]
    [InlineData("goal-running")]
    [InlineData("loop-running")]
    [InlineData("goal-created-cleared")]
    [InlineData("goal-edited")]
    [InlineData("wrong-revision")]
    [InlineData("wrong-goal")]
    [InlineData("wrong-route")]
    [InlineData("wrong-model")]
    [InlineData("wrong-creation")]
    [InlineData("archive")]
    [InlineData("archived-restored")]
    [InlineData("api")]
    [InlineData("message")]
    [InlineData("profile")]
    public void DispatchChecksFullPrivateBoundaryAndGoalRevisionUnderTheWriterLock(string change)
    {
        using var store = new SessionStore(Database);
        string id = New(store);
        var goalRevision = change == "goal-edited" ? store.SetGoal(id, "approved", 3).Revision : 0;
        var (chat, revision) = store.ReviewModel(id);
        using var peer = new SessionStore(Database);
        using var foreign = new SessionStore(Database, "other");
        var target = store;
        switch (change)
        {
            case "queue":
                peer.EnqueueInput(id, "queued", []);
                (chat, revision) = peer.ReviewModel(id);
                break;
            case "queue-reversed":
                var input = peer.EnqueueInput(id, "queued", []);
                peer.RemoveQueuedInput(id, input.Id);
                break;
            case "goal-running":
                goalRevision = peer.BeginGoalRun(id, peer.SetGoal(id, "review", 3).Revision).Goal.Revision;
                (chat, revision) = peer.ReviewModel(id);
                break;
            case "loop-running":
                peer.BeginLoopRun(id, peer.SetLoop(id, "review", 30, 2).Revision);
                (chat, revision) = peer.ReviewModel(id);
                break;
            case "goal-created-cleared":
                peer.ClearGoal(id, peer.SetGoal(id, "intervening", 2).Revision);
                break;
            case "goal-edited": peer.EditGoal(id, goalRevision, "unreviewed"); break;
            case "wrong-revision": revision++; break;
            case "wrong-goal": goalRevision++; break;
            case "wrong-route": chat = chat with { Route = Route with { Id = new string('A', 64) } }; break;
            case "wrong-model": chat = chat with { Model = "other" }; break;
            case "wrong-creation": chat = chat with { CreatedAt = chat.CreatedAt.AddTicks(1) }; break;
            case "archive": peer.Archive(id, true); break;
            case "archived-restored":
                peer.Archive(id, true);
                peer.Archive(id, false);
                break;
            case "api": Execute("INSERT INTO api_managed VALUES($id)", id); break;
            case "message": peer.Append(id, new("user", "new turn")); break;
            case "profile": target = foreign; break;
        }
        Assert.Throws<InvalidOperationException>(() => target.BeginGoalDraft(chat, revision, goalRevision, Model, Token));
        Assert.Equal(0, store.Usage().Requests);
        Assert.Equal(0, foreign.Usage().Requests);
    }

    [Fact]
    public void InterruptedGoalRemainsUnusableOnRestartAndMalformedGoalFailsClosed()
    {
        string id;
        long revision;
        using (var first = new SessionStore(Database))
        {
            id = New(first);
            revision = first.BeginGoalRun(id, first.SetGoal(id, "existing", 3).Revision).Goal.Revision;
        }
        using var store = new SessionStore(Database);
        Assert.Throws<InvalidOperationException>(() => Begin(store, id, revision));
        var paused = store.PauseGoal(id, revision);
        Execute("UPDATE session_goals SET criteria='corrupt' WHERE session_id=$id", id);
        Assert.Throws<InvalidDataException>(() => Begin(store, id, paused.Revision));
        Assert.Equal(0, store.Usage().Requests);
    }

    [Fact]
    public void DraftRequiresAnOrdinaryReviewedRouteAndTheBoundModel()
    {
        using var store = new SessionStore(Database);
        string unbound = store.Create(model: Model).Id;
        Assert.Throws<InvalidOperationException>(() => Begin(store, unbound));
        var (chat, revision) = store.ReviewModel(New(store));
        Assert.Throws<InvalidOperationException>(() => store.BeginGoalDraft(chat, revision, 0, "other", Token));
        foreach (var route in new[]
        {
            new SessionRoute(Guid.NewGuid().ToString("N"), SessionStore.CodexOrigin),
            new SessionRoute(Guid.NewGuid().ToString("N"), "Local GGUF · synthetic"),
            Route with { Origin = "https://provider.invalid/path" },
            Route with { Origin = "http://provider.invalid" }
        })
        {
            string special = store.CreateBound(null, null, Model, route).Id;
            Assert.Throws<ArgumentException>(() => Begin(store, special));
        }
        foreach (var value in new[] { "other\nmodel", "  ", "user@host", "model?private" })
        {
            var (unsafeChat, version) = store.ReviewModel(store.CreateBound(null, null, value, Route).Id);
            Assert.Throws<ArgumentException>(() => store.BeginGoalDraft(unsafeChat, version, 0, value, Token));
        }
        Assert.Equal(0, store.Usage().Requests);
    }

    [Fact]
    public void CancellationBeforeDispatchLeavesNoBillAndLaterCancellationKeepsTheReservation()
    {
        using var store = new SessionStore(Database);
        var (chat, revision) = store.ReviewModel(New(store));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => store.BeginGoalDraft(chat, revision, 0, Model, cancelled.Token));
        Assert.Equal(0, store.Usage().Requests);
        using var active = new CancellationTokenSource();
        var ticket = store.BeginGoalDraft(chat, revision, 0, Model, active.Token);
        active.Cancel();
        Assert.Equal(1, store.Usage().UnknownUsageRequests);
        Assert.True(store.SettleGoalDraft(ticket, Bill));
        Assert.Equal(new ModelUsage(Model, Bill, 1), Assert.Single(store.Usage().Models));
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("api")]
    [InlineData("different-age")]
    [InlineData("different-owner")]
    public void SettlementMustStillBelongToTheSamePrivateChat(string change)
    {
        using var store = new SessionStore(Database);
        string id = New(store);
        var ticket = Begin(store, id);
        switch (change)
        {
            case "delete": store.Delete(id); break;
            case "api": Execute("INSERT INTO api_managed VALUES($id)", id); break;
            case "different-age": Execute("UPDATE sessions SET created=created-1 WHERE id=$id", id); break;
            case "different-owner": Execute("UPDATE sessions SET profile='other' WHERE id=$id", id); break;
        }
        Assert.False(store.SettleGoalDraft(ticket, Bill));
        Assert.Equal(Zero, store.Usage().Totals);
        Assert.Equal(change is "delete" or "different-owner" ? 0 : 1, store.Usage().UnknownUsageRequests);
        if (change == "api")
        {
            Execute("DELETE FROM api_managed WHERE session_id=$id", id);
            Assert.False(store.SettleGoalDraft(ticket, Bill));
        }
    }
}
