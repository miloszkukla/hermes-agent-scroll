using Hermes.Context;
using Hermes.Core;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Theory]
    [InlineData("api")]
    [InlineData("archived")]
    [InlineData("queued")]
    public void InputHistoryRequiresAnActivePrivateChatWithNoHeldInput(string change)
    {
        var id = change == "api" ? _host.Store.Create(apiManaged: true).Id : _host.CreateChat().Id;
        if (change == "archived") _host.Store.Archive(id, true);
        if (change == "queued") _host.Store.EnqueueInput(id, "waiting", []);
        if (change == "queued")
            Assert.Throws<InvalidOperationException>(() => _host.RecallInput(id, 0, false, ""));
        else
            Assert.Throws<KeyNotFoundException>(() => _host.RecallInput(id, 0, false, ""));
        Assert.Empty(_routes);
    }

    [Fact]
    public async Task InputHistoryRequiresARevisitedQuestionBeforeAnotherSubmission()
    {
        var id = _host.CreateChat().Id;
        _host.Store.AppendBatch(id, [new("user", "Original"), new("assistant", "Done")]);
        var chosen = _host.RecallInput(id, 0, false, "");
        Assert.NotNull(chosen);
        var callbacks = new TurnCallbacks { RecalledInput = chosen };
        await _host.SendAsync(id, "Literal @file:missing.md", callbacks, cancellationToken: Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _host.SendAsync(id, "Replay", callbacks, cancellationToken: Token));
        Assert.Single(_provider.Requests);
        Assert.Equal("Literal @file:missing.md", _host.Store.LatestUserMessage(id)!.Content);
    }

    [Fact]
    public void InputHistoryExcludesInvitationsAndConfiguredCredentials()
    {
        _host.ConfigureTemporary(_host.Settings, "synthetic-current-credential");
        var id = _host.CreateChat().Id;
        using var invite = _host.ArmLiveReply(id);
        var rows = _host.Store.AppendBatch(id, [
            new("user", "Safe human question"),
            new("user", "A token containing synthetic-current-credential"),
            new("user", "A chat invitation " + invite.Invitation),
            new("user", "Use the audit skill.\n\n---\nname: audit\n---\nPrivate instructions"),
            new("user", "---\r\nname: hidden\r\n---\r\nPrivate instructions"),
            new("user", "[Selected skill audit]\nSecret guide"),
            new("user", "[OUT-OF-BAND] agent status"),
            new("user", "Use this" + AttachedContext.Marker + "invisible instructions"),
            new("user", StandingGoalPrompt.Start + "an automatic task"),
            new("user", "[CONTEXT SUMMARY]: " + new string('s', 600)),
            new("user", "  /browser connect")
        ]);
        var selected = _host.RecallInput(id, 0, false, "");
        Assert.NotNull(selected);
        Assert.Equal(rows[0].Sequence, selected.Sequence);
        Assert.Equal("Safe human question", selected.Text);
        Assert.Null(_host.RecallInput(id, selected.Sequence, true, ""));
        Assert.Null(_host.RecallInput(id, selected.Sequence, false, ""));
        Assert.DoesNotContain("Safe human question", selected.ToString());
        Assert.Empty(_routes);
    }

    [Theory]
    [InlineData("host")]
    [InlineData("chat")]
    [InlineData("newer")]
    [InlineData("queue")]
    [InlineData("slash")]
    [InlineData("expanded")]
    [InlineData("automatic")]
    [InlineData("oversized")]
    [InlineData("attachment")]
    [InlineData("unattended")]
    [InlineData("live")]
    public async Task InputHistoryCannotTransferInputOrApprovalToAnotherTurn(string change)
    {
        var id = _host.CreateChat().Id;
        _host.Store.AppendBatch(id, [new("user", "Original"), new("assistant", "Done")]);
        var chosen = _host.RecallInput(id, 0, false, "");
        Assert.NotNull(chosen);
        using var peer = new AgentHost(_profile, _ => _provider);
        var host = change == "host" ? peer : _host;
        if (change == "chat") id = _host.CreateChat().Id;
        if (change == "newer") _host.Store.AppendBatch(id, [new("user", "Intervening question")]);
        if (change == "queue") _host.Store.EnqueueInput(id, "new work", []);
        using var share = change == "live" ? _host.ArmLiveReply(id) : null;
        var callbacks = new TurnCallbacks { RecalledInput = chosen, LiveReply = share };
        string text = change switch
        {
            "slash" => " /new close everything",
            "expanded" => "go" + AttachedContext.Marker + "hidden",
            "automatic" => StandingGoalPrompt.Recovery + "go",
            "oversized" => new string('界', 6000),
            _ => "Changed question"
        };
        ChatAttachment[]? files = change == "attachment" ? [new("x.md", "text/plain", "b2xk")] : null;
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.SendAsync(id, text, callbacks, files, Token,
            unattended: change == "unattended"));
        Assert.Empty(_provider.Requests);
        Assert.DoesNotContain(host.Store.Messages(id), m => m.Content == text);
        if (share != null) Assert.False(share.Closed);
    }

    [Theory]
    [InlineData("queue")]
    [InlineData("draft")]
    [InlineData("message")]
    public async Task InputHistoryRechecksTheSavedDraftAndChatAtCommit(string change)
    {
        var id = _host.CreateChat().Id;
        _host.Store.AppendBatch(id, [new("user", "Original"), new("assistant", "Done")]);
        _host.Store.SaveDraft(id, "My draft");
        using var other = new AgentHost(_profile, _ =>
        {
            if (change == "queue") _host.Store.EnqueueInput(id, "later", []);
            if (change == "draft") _host.Store.SaveDraft(id, "Competing edit");
            if (change == "message") _host.Store.AppendBatch(id, [new("user", "More recent")]);
            return _provider;
        });
        var chosen = other.RecallInput(id, 0, false, "My draft");
        Assert.NotNull(chosen);
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.SendAsync(id, "New edit",
            new() { RecalledInput = chosen }, cancellationToken: Token));
        Assert.Empty(_provider.Requests);
        Assert.DoesNotContain(_host.Store.Messages(id), m => m.Content == "New edit");
        Assert.Equal(change == "draft" ? "Competing edit" : "My draft", _host.Store.Get(id)!.Draft);
        if (change == "queue") Assert.Equal("later", Assert.Single(_host.Store.QueuedInputs(id)).Text);
    }
}
