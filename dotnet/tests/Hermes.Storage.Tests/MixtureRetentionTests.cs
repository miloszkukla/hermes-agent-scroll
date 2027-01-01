namespace Hermes.Storage.Tests;

public sealed partial class RetentionTests
{
    [Theory]
    [InlineData(MixtureStatus.Incomplete)]
    [InlineData(MixtureStatus.Cancelled)]
    [InlineData(MixtureStatus.Declined)]
    [InlineData(MixtureStatus.Failed)]
    [InlineData(MixtureStatus.Completed)]
    public void Mixture_receipts_remain_protected_even_after_a_clean_final_answer(MixtureStatus outcome)
    {
        string id = Chat();
        MixtureDestination[] routes =
        [
            new(new(new('a', 64), "https://a.invalid"), "first"),
            new(new(new('b', 64), "https://b.invalid"), "second"),
            new(new(new('c', 64), "https://c.invalid"), "summary")
        ];
        var snapshot = _store.ReadMixture(id, null, null, _route, "Question", routes, Token);
        var run = _store.StartMixture(snapshot, Token);
        int calls = outcome == MixtureStatus.Completed ? 3 : outcome == MixtureStatus.Incomplete ? 0 : 2;
        for (int i = 0; i < calls; i++)
            Assert.True(_store.SettleMixtureRequest(_store.BeginMixtureRequest(run, i, Token), true, new(3, 5)));
        if (outcome != MixtureStatus.Incomplete)
            Assert.True(_store.FinishMixture(run, outcome, outcome == MixtureStatus.Completed ? "Done" : null, Token));
        _peer.Dispose();
        _store.ArchiveInteractive(id, true);
        Assert.Empty(Review());
        Assert.Equal(outcome, Assert.Single(_store.Mixtures(id)).Status);
        if (outcome == MixtureStatus.Completed)
        {
            Sql("DELETE FROM mixture_runs WHERE session_id=$id", id);
            Assert.Empty(Review());
        }
        var eligible = Archive(Chat());
        Assert.True(_store.TryDeleteRetained(eligible, () => true, Token, Policy));
        Assert.NotNull(_store.Get(id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Fresh_mixture_evidence_blocks_a_previously_reviewed_deletion(bool prompt)
    {
        string id = Chat();
        _store.AppendBatch(id, [new("user", "question"), new("assistant", "reply")]);
        var old = Archive(id);
        _peer.Dispose();
        Sql(prompt
            ? "INSERT INTO mixture_prompts SELECT id FROM messages WHERE session_id=$id AND role='user'"
            : "INSERT INTO mixture_runs(id,session_id,advisors,started) VALUES(lower(hex(randomblob(16))),$id,2,1)",
            id);
        Assert.False(_store.TryDeleteRetained(old, () => throw new InvalidOperationException(), Token, Policy));
        Assert.Empty(Review());
        Assert.NotNull(_store.Get(id));
    }
}
