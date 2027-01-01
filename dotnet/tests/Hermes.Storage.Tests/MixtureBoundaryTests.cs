using Hermes.Core;

namespace Hermes.Storage.Tests;

public sealed partial class MixtureTests
{
    [Theory]
    [InlineData("duplicate")]
    [InlineData("with-key")]
    [InlineData("path")]
    [InlineData("raw-url")]
    [InlineData("token")]
    [InlineData("network")]
    [InlineData("model-query")]
    [InlineData("owner")]
    [InlineData("count")]
    public void Reviewed_provider_labels_reject_credentials_hidden_destinations_and_ambiguous_routes(string invalid)
    {
        var targets = Targets();
        var primary = _primary;
        switch (invalid)
        {
            case "duplicate": targets[1] = new(Route('b'), "FIRST"); break;
            case "with-key": targets[2] = new(Route('a') with { Origin = "https://key@fixture.invalid" }, "aggregate"); break;
            case "path": targets[2] = new(Route('c') with { Origin = "https://fixture.invalid/private" }, "aggregate"); break;
            case "raw-url": targets[2] = new(Route('c') with { Id = "https://private.invalid/?key=12345" }, "aggregate"); break;
            case "token": targets[1] = new(Route('b'), "sk-test-0123456789abcdef"); break;
            case "network": targets[2] = new(Route('c') with { Origin = "http://remote.invalid" }, "aggregate"); break;
            case "model-query": targets[2] = new(Route('c'), "assistant?api_key=12345"); break;
            case "owner": primary = null!; break;
            case "count": targets = targets[..2]; break;
        }
        Assert.ThrowsAny<ArgumentException>(() => _store.ReadMixture(null, null, "normal", primary, "question", targets, Token));
        Assert.Empty(_peer.List());
        Assert.Equal(0, _peer.Usage().Requests);
    }

    [Fact]
    public void Prompt_and_answer_limits_are_checked_before_writes_and_cancelled_approval_is_spent()
    {
        Assert.Throws<ArgumentException>(() => Review(prompt: new('x', 4001)));
        Assert.Throws<ArgumentException>(() => Review(prompt: new('界', 3000)));
        var cancelled = Review();
        Assert.ThrowsAny<OperationCanceledException>(() => _store.StartMixture(cancelled, new(true)));
        Assert.Throws<InvalidOperationException>(() => _store.StartMixture(cancelled, Token));
        Assert.Empty(_peer.List());
        var run = Ready(Review(prompt: new('x', 4000)));
        Assert.Throws<ArgumentException>(() =>
            _store.FinishMixture(run, MixtureStatus.Completed, new('x', 12289), Token));
        Assert.Throws<ArgumentException>(() =>
            _store.FinishMixture(run, MixtureStatus.Declined, "a partial answer", Token));
        Assert.Empty(_peer.Messages(run.SessionId));
        Assert.True(_store.FinishMixture(run, MixtureStatus.Completed, new('x', 12288), Token));
        Assert.False(_store.FinishMixture(run, MixtureStatus.Completed, "again", Token));
        Assert.Equal(2, _peer.Messages(run.SessionId).Count);
    }

    [Fact]
    public void A_third_advisor_and_shared_aggregator_model_still_receive_distinct_bills()
    {
        MixtureDestination[] routes =
        [
            new(Route('a'), "first"), new(Route('a'), "second"),
            new(Route('b'), "third"), new(Route('a'), "first")
        ];
        var snapshot = _store.ReadMixture(null, null, "normal", _primary, "sample", routes, Token);
        var run = _store.StartMixture(snapshot, Token);
        foreach (int index in new[] { 1, 0, 2, 3 })
        {
            var call = _store.BeginMixtureRequest(run, index, Token);
            Assert.True(_store.SettleMixtureRequest(call, true, new(index + 1, 1)));
        }
        Assert.True(_store.FinishMixture(run, MixtureStatus.Completed, "answer", Token));
        var report = _peer.Usage();
        Assert.Equal(new TokenUsage(10, 4), report.Totals);
        Assert.Equal(4, report.Requests);
        Assert.Equal(0, report.UnknownUsageRequests);
        var repeated = Assert.Single(report.MixtureRoutes, route => route.Model == "first");
        Assert.Equal(2, repeated.Requests);
        Assert.Equal(new TokenUsage(5, 2), repeated.Totals);
        Assert.Equal(3, Assert.Single(Assert.Single(_peer.Mixtures(snapshot.SessionId)).Requests, c => c.Aggregator).Index);
    }

    [Fact]
    public void An_overflowing_bill_keeps_the_first_charge_and_seals_the_other_as_unknown()
    {
        var run = _store.StartMixture(Review(), Token);
        var first = _store.BeginMixtureRequest(run, 0, Token);
        var second = _store.BeginMixtureRequest(run, 1, Token);
        Assert.True(_store.SettleMixtureRequest(first, true, new(3, 5)));
        Assert.False(_store.SettleMixtureRequest(second, true, new(long.MaxValue, 0)));
        Assert.False(_store.SettleMixtureRequest(second, true, new(3, 1)));
        Assert.Throws<InvalidOperationException>(() => _store.BeginMixtureRequest(run, 2, Token));
        Assert.True(_store.FinishMixture(run, MixtureStatus.Failed, token: Token));
        Assert.Equal(1, _peer.Usage().UnknownUsageRequests);
        Assert.Equal(new TokenUsage(3, 5), _peer.Usage().Totals);
        var request = Assert.Single(_peer.Mixtures(run.SessionId)).Requests[1];
        Assert.Equal(MixtureRequestStatus.Failed, request.Status);
        Assert.Null(request.Usage);
    }

    [Fact]
    public void Failed_and_declined_runs_have_bounded_private_views_and_cannot_replay()
    {
        string id = Chat();
        var run = _store.StartMixture(Review(id), Token);
        Assert.True(_store.SettleMixtureRequest(_store.BeginMixtureRequest(run, 0, Token), true, new(1, 0)));
        Assert.True(_store.SettleMixtureRequest(_store.BeginMixtureRequest(run, 1, Token), true, new(0, 0)));
        Assert.True(_store.FinishMixture(run, MixtureStatus.Declined, token: Token));
        Assert.Throws<InvalidOperationException>(() => _store.BeginMixtureRequest(run, 2, Token));
        var next = _store.StartMixture(Review(id), Token);
        Assert.True(_store.FinishMixture(next, MixtureStatus.Failed, token: Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => _peer.Mixtures(id, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => _peer.Mixtures(id, 201));
        Assert.Equal(next.Id, Assert.Single(_peer.Mixtures(id, 1)).Id);
        Assert.Equal([MixtureStatus.Failed, MixtureStatus.Declined], _peer.Mixtures(id).Select(r => r.Status));
        Assert.Equal(2, _peer.Usage().Requests);
        Assert.Empty(_peer.Messages(id));
    }
}
