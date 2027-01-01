using Hermes.Core;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Theory]
    [InlineData("Visible. <thi", "Visible. ")]
    [InlineData("Visible. <think>private", "Visible. ")]
    [InlineData("<think flag='>'>private</think>Answer.", "Answer.")]
    [InlineData("Visible. <reasoning>private<thought>other</thought></reasoning>OK.", "Visible. OK.")]
    [InlineData("answer\u001b[0m", "")]
    [InlineData("answer\u202efake", "")]
    [InlineData("safe\nx\n", "safe\nx\n")]
    [InlineData("Visible. hermes-live:partial", "Visible. ")]
    [InlineData("Visible. HERMES-LIVE:", "Visible. ")]
    [InlineData("Visible. fixture-cr", "Visible. ")]
    [InlineData("Visible. fixture-credential!", "Visible. ***!")]
    [InlineData("Visible. sk-fix", "Visible. ")]
    [InlineData("Visible. Bearer xx", "Visible. Bearer ")]
    [InlineData("Visible. token=\"fixture", "Visible. token=\"")]
    [InlineData("Visible. https://test:password", "Visible. https://")]
    public void LiveReplyProtectsEachReplacementBeforeASecretOrTagIsComplete(string source, string expected) =>
        Assert.Equal(expected, LiveReplyPublication.Preview(source, ["fixture-credential"]));

    [Fact]
    public void LiveReplyDetectsThePublicMarkerBeforeAcceptingACompleteCanonicalInvitation()
    {
        Assert.False(LiveReplyShare.ContainsInvitation(null));
        Assert.False(LiveReplyShare.ContainsInvitation("ordinary live chat"));
        Assert.True(LiveReplyShare.ContainsInvitation("message HERMES-LIVE:"));
        Assert.False(LiveReplyShare.ValidInvitation(LiveReplyShare.InvitationPrefix));
        using var invitation = _host.ArmLiveReply(_host.CreateChat().Id);
        Assert.True(LiveReplyShare.ValidInvitation(invitation.Invitation));
        Assert.False(LiveReplyShare.ValidInvitation(invitation.Invitation + " "));
        Assert.False(LiveReplyShare.ValidInvitation(invitation.Invitation[..^1] + "!"));
    }

    [Theory]
    [InlineData("archive")]
    [InlineData("delete")]
    [InlineData("goal")]
    [InlineData("model")]
    public void LiveReplyOtherLocalActionsRetirePendingInvitations(string action)
    {
        var id = _host.CreateChat().Id;
        using var invitation = _host.ArmLiveReply(id);
        switch (action)
        {
            case "archive": _host.ArchiveChat(id, true); break;
            case "delete": _host.DeleteChat(id); break;
            case "goal": _host.SaveGoal(id, 0, "Perform a synthetic test", []); break;
            case "model": _host.ChooseChatModel(_host.ReviewProvider(id), "different"); break;
        }
        Assert.True(invitation.Closed);
        Assert.Empty(_provider.Requests);
    }

    [Fact]
    public async Task LiveReplyHostShutdownRevokesUnclaimedAndConnectedInvitations()
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(15));
        var active = _host.CreateChat().Id;
        var pending = _host.CreateChat().Id;
        LiveReplyShare connected;
        LiveReplyShare armed;
        Task watching;
        using (var owner = new AgentHost(_profile, _ => _provider))
        {
            connected = owner.ArmLiveReply(active);
            armed = owner.ArmLiveReply(pending);
            var ready = Signal();
            watching = _host.ObserveLiveReplyAsync(active, connected.Invitation,
                _ => ready.TrySetResult(), lifetime.Token);
            await ready.Task.WaitAsync(lifetime.Token);
        }
        Assert.True(armed.Closed);
        Assert.True(connected.Closed);
        await watching.WaitAsync(lifetime.Token);
        Assert.Empty(_host.Store.Messages(active));
        Assert.Empty(_host.Store.Messages(pending));
    }

    [Fact]
    public async Task LiveReplyObserverShutdownLeavesTheOwnersTurnEligibleForOrdinaryPrivateSending()
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(15));
        var id = _host.CreateChat().Id;
        using var share = _host.ArmLiveReply(id);
        Task watching;
        using (var viewer = new AgentHost(_profile, _ => _provider))
        {
            var ready = Signal();
            watching = viewer.ObserveLiveReplyAsync(id, share.Invitation,
                _ => ready.TrySetResult(), lifetime.Token);
            await ready.Task.WaitAsync(lifetime.Token);
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watching);
        Assert.Empty(_host.Store.Messages(id));
        await _host.SendAsync(id, "ordinary", cancellationToken: lifetime.Token);
        Assert.True(share.Closed);
        Assert.Single(_provider.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LiveReplySegmentOverflowClearsInsteadOfClippingOrMixingReplies(bool multibyte)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(20));
        var token = lifetime.Token;
        var first = Signal();
        var second = Signal();
        var third = Signal();
        int calls = 0;
        var provider = new LiveProvider(async (write, ct) =>
        {
            if (++calls == 1)
            {
                write("Before.");
                await first.Task.WaitAsync(ct);
                write(multibyte ? new string('界', 23000) : new string('X', 65537));
                write("Still too long.");
                await second.Task.WaitAsync(ct);
                return new("assistant", "Saved.", [new("call", "read_file", """{"path":"missing"}""")]);
            }
            write("After.");
            await third.Task.WaitAsync(ct);
            return new("assistant", "After.");
        });
        using var owner = new AgentHost(_profile, _ => provider);
        var id = owner.CreateChat(workspace: _workspace).Id;
        using var share = owner.ArmLiveReply(id);
        var frames = new LiveFrames();
        var watching = _host.ObserveLiveReplyAsync(id, share.Invitation, frames.Receive, token);
        await frames.WaitAsync(_ => true, token);
        var sending = owner.SendAsync(id, "direct", LiveCallbacks(share), cancellationToken: token);
        try
        {
            var before = await frames.WaitAsync(f => f.Text == "Before.", token);
            first.SetResult();
            await frames.WaitAsync(f => f.Text == "" && f.BaseSequence == before.BaseSequence, token);
            second.SetResult();
            var after = await frames.WaitAsync(f => f.Text == "After.", token);
            Assert.True(after.BaseSequence > before.BaseSequence);
        }
        finally
        {
            first.TrySetResult();
            second.TrySetResult();
            third.TrySetResult();
        }
        Assert.Equal("After.", (await sending).Content);
        await watching.WaitAsync(token);
        Assert.All(frames.All, frame => Assert.True(frame.Text is "" or "Before." or "After."));
    }
}
