using Hermes.Tools;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Theory]
    [InlineData("memory")]
    [InlineData("skills")]
    public async Task WriteInboxRequiresFreshReviewsWhenAnotherClientRestoresTheOriginalMode(string area)
    {
        var review = await StageInboxWrite(area);
        var original = _host.GetWriteMode(area);
        using var other = new AgentHost(_profile, _ => _provider);
        var current = other.GetWriteMode(area);
        Assert.True(current.Enabled);
        Assert.Throws<InvalidOperationException>(() => other.SetWriteMode(original, false));
        current = other.SetWriteMode(current, false);
        Assert.Throws<InvalidOperationException>(() => _host.SetWriteMode(original, false));
        other.SetWriteMode(current, true);
        Assert.Throws<InvalidOperationException>(() => _host.SetWriteMode(original, false));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.DecideWriteAsync(review, true, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.DecideWriteAsync(review, false, Token));
        var refreshed = other.ReviewWrite(area, review.Item.Id);
        Assert.Equal(review.Content, refreshed.Content);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.DecideWriteAsync(refreshed, false, Token));
        Assert.Equal(WriteStatus.Rejected, await other.DecideWriteAsync(refreshed, false, Token));
        Assert.Empty(_host.PendingWrites(area));
        AssertInboxFilesAbsent();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task WriteInboxOnlyOneOfTwoClientsCanSettleTheSameReview(bool left, bool right)
    {
        var first = await StageInboxWrite("memory");
        using var other = new AgentHost(_profile, _ => _provider);
        var second = other.ReviewWrite("memory", first.Item.Id);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<WriteStatus?> Settle(AgentHost host, WriteReview review, bool apply)
        {
            await gate.Task.WaitAsync(Token);
            try { return await host.DecideWriteAsync(review, apply, Token); }
            catch (InvalidOperationException) { return null; }
        }
        var a = Settle(_host, first, left);
        var b = Settle(other, second, right);
        gate.SetResult();
        var results = await Task.WhenAll(a, b);
        Assert.Single(results, result => result == null);
        var winner = Assert.Single(results, result => result != null);
        Assert.Equal((results[0] != null ? left : right) ? WriteStatus.Applied : WriteStatus.Rejected, winner);
        if (winner == WriteStatus.Applied) Assert.Equal(InboxNote, Assert.Single(_host.Library.Memory.Read("memory")));
        else AssertInboxFilesAbsent();
        Assert.Empty(_host.PendingWrites("memory"));
        Assert.Empty(other.PendingWrites("memory"));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("skills")]
    public async Task WriteInboxPreservesOperatorChangesWhenTheReviewedTargetBecomesStale(string area)
    {
        var review = await StageInboxWrite(area);
        const string latest = "Operator wrote a more recent instruction.";
        if (area == "memory")
            await _host.Library.Memory.UpdateAsync("memory", [new("add", latest)], Token);
        else
            await _host.Library.Skills.SaveAsync(InboxSkill, SkillCatalog.Template(InboxSkill, "Operator guide.", latest),
                cancellationToken: Token);

        Assert.Equal(WriteStatus.Conflict, await _host.DecideWriteAsync(review, true, Token));
        Assert.Empty(_host.PendingWrites(area));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.DecideWriteAsync(review, true, Token));
        if (area == "memory")
            Assert.Equal(latest, Assert.Single(_host.Library.Memory.Read("memory")));
        else
        {
            string body = _host.Library.Skills.Read(InboxSkill);
            Assert.Contains(latest, body);
            Assert.DoesNotContain("CanaryLedger", body);
        }
    }

    [Theory]
    [InlineData("memory", AccessMode.ReadOnly, Toolset.None, false)]
    [InlineData("skills", AccessMode.Chat, Toolset.None, false)]
    [InlineData("memory", AccessMode.Ask, Toolset.Memory, true)]
    [InlineData("skills", AccessMode.Ask, Toolset.Skills, true)]
    public async Task WriteInboxRechecksBothLiveAndPersistedPermissions(string area, AccessMode mode,
        Toolset disabled, bool persisted)
    {
        var review = await StageInboxWrite(area);
        var settings = _host.Settings with { Access = mode, DisabledToolsets = disabled };
        if (persisted) _profile.Save(settings);
        else _host.ConfigureTemporary(settings);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.DecideWriteAsync(review, true, Token));
        var blocked = _host.ReviewWrite(area, review.Item.Id);
        Assert.False(blocked.CanApply);
        Assert.True(blocked.CanDiscard);
        Assert.Contains("CanaryLedger", blocked.Content);
        Assert.Equal(WriteStatus.Rejected, await _host.DecideWriteAsync(blocked, false, Token));
        AssertInboxFilesAbsent();
    }

    [Fact]
    public async Task WriteInboxPauseBlocksApplyingButPreservesPendingReadRejectAndModeControl()
    {
        var memory = await StageInboxWrite("memory");
        var skills = await StageInboxWrite("skills");
        _host.Pause.Engage("private reason for pausing");
        var error = await Assert.ThrowsAsync<DispatchPausedException>(() => _host.DecideWriteAsync(memory, true, Token));
        Assert.DoesNotContain("private reason", error.Message);
        Assert.Equal(memory.Item, Assert.Single(_host.PendingWrites("memory")));
        Assert.Equal(memory.Content, _host.ReviewWrite("memory", memory.Item.Id).Content);
        Assert.Equal(WriteStatus.Rejected, await _host.DecideWriteAsync(skills, false, Token));
        Assert.False(_host.SetWriteMode(_host.GetWriteMode("skills"), false).Enabled);
        AssertInboxFilesAbsent();
        Assert.True(_host.Pause.Resume());
        AssertInboxFilesAbsent();
        Assert.Equal(WriteStatus.Applied, await _host.DecideWriteAsync(memory, true, Token));
        Assert.Equal(InboxNote, Assert.Single(_host.Library.Memory.Read("memory")));
    }

    [Fact]
    public async Task WriteInboxCancellationBeforeClaimLeavesTheItemUndecided()
    {
        var review = await StageInboxWrite("memory");
        foreach (bool apply in new[] { true, false })
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _host.DecideWriteAsync(review, apply, new(true)));
        Assert.Equal(review.Item, Assert.Single(_host.PendingWrites("memory")));
        AssertInboxFilesAbsent();
        Assert.Equal(WriteStatus.Rejected, await _host.DecideWriteAsync(review, false, Token));
    }
}
