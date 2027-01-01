using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed partial class MixtureTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesMixture-");
    private readonly SessionStore _store;
    private readonly SessionStore _peer;
    private readonly SessionRoute _primary = Route('0');
    private string Database => Path.Combine(_root.FullName, "conversations.db");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public MixtureTests()
    {
        _store = new SessionStore(Database, "work");
        _peer = new SessionStore(Database, "work");
    }

    public void Dispose()
    {
        _peer.Dispose();
        _store.Dispose();
        _root.Delete(true);
    }

    private static SessionRoute Route(char key) => new(new(key, 64), $"https://route-{key}.invalid");
    private static MixtureDestination[] Targets() =>
        [new(Route('a'), "first"), new(Route('b'), "second"), new(Route('c'), "aggregate")];

    private string Chat() => _store.CreateBound(null, null, "normal", _primary).Id;
    private MixtureSnapshot Review(string? id = null, string prompt = "literal prompt") =>
        _store.ReadMixture(id, null, "normal", _primary, prompt, Targets(), Token);

    private MixtureLease Ready(MixtureSnapshot review)
    {
        var lease = _store.StartMixture(review, Token);
        for (int i = 0; i < 3; i++)
            Assert.True(_store.SettleMixtureRequest(_store.BeginMixtureRequest(lease, i, Token), true, new(i + 1, 1)));
        return lease;
    }

    private void Sql(string query, string id)
    {
        using var ledger = new SqliteConnection($"Data Source={Database};Pooling=False;Foreign Keys=True");
        ledger.Open();
        using var command = ledger.CreateCommand();
        command.CommandText = query;
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    [Fact]
    public void Fresh_review_reserves_no_data_or_cost_and_admission_is_one_use_and_owner_bound()
    {
        var targets = Targets();
        var review = _store.ReadMixture(null, "workspace", "normal", _primary, "literal", targets, Token);
        targets[0] = new(Route('f'), "substitution");
        Assert.Empty(_store.List());
        Assert.Empty(_peer.List());
        Assert.Null(review.Session);
        Assert.Equal(0, _store.Usage().Requests);
        Assert.Throws<InvalidOperationException>(() => _peer.StartMixture(review, Token));
        var lease = _store.StartMixture(review, Token);
        Assert.Throws<InvalidOperationException>(() => _store.StartMixture(review, Token));
        var created = Assert.Single(_peer.List());
        Assert.Equal(review.SessionId, created.Id);
        Assert.Equal(lease.SessionId, created.Id);
        Assert.Equal("workspace", created.Workspace);
        Assert.Equal("normal", created.Model);
        Assert.Equal(_primary, _peer.Destination(created.Id).Route);
        Assert.False(created.ApiManaged);
        Assert.Empty(_peer.Messages(created.Id));
        Assert.Equal(MixtureStatus.Incomplete, Assert.Single(_peer.Mixtures(created.Id)).Status);
        Assert.Throws<InvalidOperationException>(() => _peer.CheckMixture(lease));
        Assert.Throws<InvalidOperationException>(() => _peer.BeginMixtureRequest(lease, 0, Token));
        Assert.False(_peer.FinishMixture(lease, MixtureStatus.Cancelled, token: Token));
        var first = _store.BeginMixtureRequest(lease, 0, Token);
        Assert.False(_peer.SettleMixtureRequest(first, true, new(5, 5)));
        Assert.True(_store.SettleMixtureRequest(first, false, new(2, 1)));
        Assert.True(_store.FinishMixture(lease, MixtureStatus.Failed, token: Token));
        var route = Assert.Single(_peer.Usage().MixtureRoutes);
        Assert.Equal("first", route.Model);
        Assert.Equal(Route('a').Id, route.RouteId);
        Assert.Empty(_peer.Messages(created.Id));
    }

    [Fact]
    public void Billed_models_and_unknown_usage_do_not_change_the_chat_provider_or_duplicate_totals()
    {
        string id = Chat();
        _store.SaveDraft(id, "editor text");
        var review = Review(id, "/literal question");
        Assert.Empty(review.Session!.Draft);
        var lease = _store.StartMixture(review, Token);
        var first = _store.BeginMixtureRequest(lease, 0, Token);
        var second = _store.BeginMixtureRequest(lease, 1, Token);
        Assert.Throws<InvalidOperationException>(() => _store.BeginMixtureRequest(lease, 0, Token));
        Assert.Throws<InvalidOperationException>(() => _store.BeginMixtureRequest(lease, 2, Token));
        Assert.Throws<InvalidOperationException>(() => _store.FinishMixture(lease, MixtureStatus.Completed, "premature", Token));
        Assert.True(_store.SettleMixtureRequest(second, true, null));
        Assert.True(_store.SettleMixtureRequest(first, true, new(3, 5, 2)));
        Assert.False(_store.SettleMixtureRequest(first, true, new(100, 100)));
        var third = _store.BeginMixtureRequest(lease, 2, Token);
        Assert.Equal(2, _peer.Usage().UnknownUsageRequests);
        Assert.Empty(_peer.Messages(id));
        Assert.True(_store.SettleMixtureRequest(third, true, new(7, 9, 3)));
        Assert.Null(_peer.UnreadCompletion(id));
        Assert.True(_store.FinishMixture(lease, MixtureStatus.Completed, "final", Token));
        Assert.Equal(_peer.Messages(id)[^1].Sequence, _peer.UnreadCompletion(id));
        Assert.False(_store.FinishMixture(lease, MixtureStatus.Cancelled, token: Token));
        Assert.Throws<InvalidOperationException>(() => _store.CheckMixture(lease));
        var receipt = Assert.Single(_peer.Mixtures(id));
        Assert.Equal(MixtureStatus.Completed, receipt.Status);
        Assert.NotNull(receipt.FinishedAt);
        Assert.Equal([false, false, true], receipt.Requests.Select(x => x.Aggregator));
        Assert.Equal([0, 1, 2], receipt.Requests.Select(x => x.Index));
        Assert.All(receipt.Requests, r => Assert.Equal(MixtureRequestStatus.Succeeded, r.Status));
        Assert.Null(receipt.Requests[1].Usage);
        var report = _peer.Usage();
        Assert.Equal(new TokenUsage(10, 14, 5), report.Totals);
        Assert.Equal(3, report.Requests);
        Assert.Equal(1, report.UnknownUsageRequests);
        Assert.Equal(3, report.MixtureRoutes.Count);
        Assert.Equal(1, Assert.Single(report.MixtureRoutes, r => r.Model == "second").UnknownUsageRequests);
        Assert.Equal(3, report.Models.Count);
        Assert.Equal(3, Assert.Single(report.Sessions).Requests);
        var hidden = _peer.Usage(countsOnly: true);
        Assert.Equal(1, hidden.UnknownUsageRequests);
        Assert.Empty(hidden.MixtureRoutes);
        Assert.Empty(hidden.Models);
        var old = _peer.Usage(through: DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1)));
        Assert.Empty(old.MixtureRoutes);
        Assert.Equal(0, old.UnknownUsageRequests);
        Assert.Equal("normal", _peer.Get(id)!.Model);
        Assert.Equal(_primary, _peer.Destination(id).Route);
        Assert.Equal("editor text", _peer.Get(id)!.Draft);
        Assert.Equal(["/literal question", "final"], _peer.Messages(id).Select(x => x.Content));
        Assert.Equal(["user", "assistant"], _peer.ActiveMessages(id).Select(x => x.Role));
    }

    [Fact]
    public void Cancellation_keeps_late_charges_without_reopening_the_run_or_writing_an_answer()
    {
        string id = Chat();
        _store.SaveDraft(id, "unsent");
        var lease = _store.StartMixture(Review(id), Token);
        var first = _store.BeginMixtureRequest(lease, 0, Token);
        var second = _store.BeginMixtureRequest(lease, 1, Token);
        Assert.True(_store.FinishMixture(lease, MixtureStatus.Cancelled, token: Token));
        Assert.Throws<InvalidOperationException>(() => _store.BeginMixtureRequest(lease, 2, Token));
        _peer.SetModel(id, "other");
        _peer.Archive(id, true);
        Assert.True(_store.SettleMixtureRequest(first, false, new(4, 1, 1)));
        Assert.True(_store.SettleMixtureRequest(second, true, null));
        Assert.False(_store.SettleMixtureRequest(first, true, new(10, 10)));
        var receipt = Assert.Single(_peer.Mixtures(id));
        Assert.Equal(MixtureStatus.Cancelled, receipt.Status);
        Assert.Equal(MixtureRequestStatus.Failed, receipt.Requests[0].Status);
        Assert.Equal(new TokenUsage(4, 1, 1), _peer.Usage().Totals);
        Assert.Equal(2, _peer.Usage().Requests);
        Assert.Equal(1, _peer.Usage().UnknownUsageRequests);
        Assert.Equal("unsent", _peer.Get(id)!.Draft);
        Assert.Empty(_peer.Messages(id));
    }
}
