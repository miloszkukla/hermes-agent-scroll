using Hermes.Core;

namespace Hermes.Storage.Tests;

public sealed partial class MixtureTests
{
    [Fact]
    public void SessionReportIncludesOnlyTheSelectedPrivateChatAcrossAllThreeLedgers()
    {
        string selected = Chat(), another = Chat();
        _store.AddUsage(another, 906, 703, "unrelated-model", 5);
        _store.AddTierUsage(another, "another-tier", new TokenUsage(2, 1) { Tier = new("priority", null, true) });
        _store.AddUsage(selected, 103, 37, "first", 101);
        _store.AddTierUsage(selected, "tier", new TokenUsage(7, 3) { Tier = new("fast", null, true) });
        var lease = _store.StartMixture(Review(selected), Token);
        var first = _store.BeginMixtureRequest(lease, 0, Token);
        var second = _store.BeginMixtureRequest(lease, 1, Token);
        Assert.True(_store.SettleMixtureRequest(first, true, new(3, 5, 2)));
        Assert.True(_store.SettleMixtureRequest(second, false, null));
        Assert.True(_store.FinishMixture(lease, MixtureStatus.Cancelled, token: Token));
        var unrelated = _store.StartMixture(Review(another), Token);
        _store.BeginMixtureRequest(unrelated, 0, Token);
        Assert.True(_store.FinishMixture(unrelated, MixtureStatus.Cancelled, token: Token));
        _store.SaveDraft(selected, "not part of usage");
        var before = _store.Get(selected);
        var snapshot = _peer.ReadContext(selected, false, null, Token, privateReport: true);
        var usage = Assert.IsType<UsageReport>(snapshot.Usage);
        Assert.Equal(4, usage.Requests);
        Assert.Equal(2, usage.UnknownUsageRequests);
        Assert.Equal(new TokenUsage(113, 45, 103), usage.Totals);
        Assert.Equal(selected, Assert.Single(usage.Sessions).Id);
        Assert.Empty(Assert.Single(usage.Sessions).Title);
        Assert.Empty(usage.MixtureRoutes);
        Assert.Empty(usage.Daily);
        Assert.DoesNotContain(usage.Models, row => row.Model == "unrelated-model");
        Assert.Equal("tier", Assert.Single(usage.ServiceTiers).Model);
        Assert.Equal(before, _store.Get(selected));
        Assert.Equal(7, _store.Usage().Requests);
        Assert.Equal(4, _store.Usage().UnknownUsageRequests);
        Assert.Null(_store.ReadContext(selected, false, null, Token).Usage);
    }

    [Fact]
    public void SessionReportRefusesSharedMissingDeletedAndOtherProfileConversations()
    {
        var id = Chat();
        string api = _store.Create("Shared", apiManaged: true).Id;
        using var other = new SessionStore(Database, "other");
        Assert.Throws<KeyNotFoundException>(() => _store.ReadContext(api, false, null, Token, privateReport: true));
        Assert.Throws<KeyNotFoundException>(() => other.ReadContext(id, false, null, Token, privateReport: true));
        Assert.Throws<KeyNotFoundException>(() => _store.ReadContext("", false, null, Token, privateReport: true));
        _store.Delete(id);
        Assert.Throws<KeyNotFoundException>(() => _peer.ReadContext(id, false, null, Token, privateReport: true));
    }
}
