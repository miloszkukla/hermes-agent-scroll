using System.Text;
using System.Text.Json;
using Hermes.Context;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private static TurnCallbacks LiveCallbacks(LiveReplyShare invitation) =>
        new(Approve: Allow) { LiveReply = invitation };

    [Fact]
    public async Task LiveReplyIsOneExplicitHostAndSessionBoundAction()
    {
        Assert.Contains("live", AgentHost.ReservedBundleCommands);
        var id = _host.CreateChat().Id;
        using var share = _host.ArmLiveReply(id);
        Assert.Equal(id, share.SessionId);
        Assert.True(LiveReplyShare.ContainsInvitation("watch " + share.Invitation + "."));
        Assert.DoesNotContain(share.Invitation, JsonSerializer.Serialize(share));
        Assert.DoesNotContain(share.Invitation, share.ToString());
        Assert.False(_host.ChatInUse(id));
        Assert.False(share.Connected);
        Assert.False(share.Closed);
        Assert.InRange(share.ExpiresAt, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(2));
        Assert.Throws<InvalidOperationException>(() => _host.ArmLiveReply(id));
        using var peer = new AgentHost(_profile, _ => _provider);
        var callbacks = LiveCallbacks(share);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            peer.SendAsync(id, "different host", callbacks, cancellationToken: Token));
        Assert.False(share.Closed);
        var reply = await _host.SendAsync(id, "selected", callbacks, cancellationToken: Token);
        Assert.Equal("Done", reply.Content);
        Assert.True(share.Closed);
        var replay = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _host.SendAsync(id, "another", callbacks, cancellationToken: Token));
        Assert.Contains("start a new share", replay.Message);
        Assert.Single(_provider.Requests);
        Assert.Equal("selected", Assert.Single(_host.Store.Messages(id), m => m.Role == "user").Content);
        Assert.DoesNotContain(share.Invitation, _host.Store.ExportJson(id));
    }

    [Fact]
    public async Task LiveReplyAnOrdinaryTurnDisarmsWithoutSharingAndADisposedShareCannotBeReused()
    {
        var id = _host.CreateChat().Id;
        using var share = _host.ArmLiveReply(id);
        _provider.Respond = (_, _) =>
        {
            Assert.True(share.Closed);
            return Task.FromResult(new ChatMessage("assistant", "private"));
        };
        Assert.Equal("private", (await _host.SendAsync(id, "ordinary", cancellationToken: Token)).Content);
        using var second = _host.ArmLiveReply(id);
        second.Dispose();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _host.SendAsync(id, "attempt", LiveCallbacks(second), cancellationToken: Token));
        Assert.Single(_provider.Requests);
    }

    [Theory]
    [InlineData("api")]
    [InlineData("archived")]
    [InlineData("unbound")]
    [InlineData("different-route")]
    [InlineData("paused")]
    [InlineData("queued")]
    public void LiveReplyArmingIsRestrictedToAnIdleBoundPrivateChat(string state)
    {
        var chat = state is "api" or "unbound"
            ? _host.Store.Create(model: "local", apiManaged: state == "api")
            : _host.CreateChat();
        switch (state)
        {
            case "archived": _host.Store.Archive(chat.Id, true); break;
            case "different-route": _host.ConfigureTemporary(_host.Settings with { BaseUrl = "https://other.invalid/v1" }); break;
            case "paused": _host.Pause.Engage(); break;
            case "queued": _host.Store.EnqueueInput(chat.Id, "held", []); break;
        }
        if (state is "api" or "archived")
            Assert.Throws<KeyNotFoundException>(() => _host.ArmLiveReply(chat.Id));
        else
            Assert.ThrowsAny<InvalidOperationException>(() => _host.ArmLiveReply(chat.Id));
        Assert.Empty(_routes);
        Assert.Empty(_host.Store.Messages(chat.Id));
        if (state == "unbound") Assert.Null(_host.ReviewProvider(chat.Id).PreviousOrigin);
    }

    [Theory]
    [InlineData("automation")]
    [InlineData("session")]
    [InlineData("attachment")]
    [InlineData("expanded")]
    [InlineData("reference")]
    [InlineData("queue")]
    [InlineData("queue-claim")]
    [InlineData("settings")]
    [InlineData("external")]
    [InlineData("credential")]
    [InlineData("override")]
    [InlineData("workspace")]
    [InlineData("no-approval")]
    [InlineData("pause")]
    [InlineData("message")]
    [InlineData("worker")]
    public async Task LiveReplyRejectsAStaleOrIneligibleTurnBeforeGeneration(string change)
    {
        var chat = _host.CreateChat(workspace: _workspace);
        using var invitation = _host.ArmLiveReply(chat.Id);
        var callbacks = LiveCallbacks(invitation);
        string id = chat.Id;
        string text = "selected";
        ChatAttachment[]? files = null;
        QueueClaim? queued = null;
        switch (change)
        {
            case "session": id = _host.CreateChat().Id; break;
            case "attachment": files = [new("temporary.md", "text/plain", "b2s=")]; break;
            case "expanded": text += AttachedContext.Marker + "private"; break;
            case "reference": text += " @file:readme.md"; break;
            case "settings": _host.ConfigureTemporary(_host.Settings with { OutputTokens = 700 }); break;
            case "external": _profile.Save(_host.Settings with { Instructions = "Other profile changes" }); break;
            case "credential": _host.ConfigureTemporary(_host.Settings, "synthetic-other-key"); break;
            case "message": _host.Store.Append(id, new("user", "other operator")); break;
            case "pause": _host.Pause.Engage(); break;
            case "queue": _host.Store.EnqueueInput(id, "waiting", []); break;
            case "queue-claim":
                var held = _host.Store.EnqueueInput(id, text, []);
                queued = new(held.Id, chat.Model, chat.Workspace, [held.Id]);
                break;
            case "no-approval": callbacks = callbacks with { Approve = null }; break;
            case "worker": callbacks = callbacks with { WorkerScope = new() }; break;
        }
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => _host.SendAsync(id, text, callbacks, files, Token,
            unattended: change == "automation", workspaceOnly: change == "workspace",
            modelOverride: change == "override" ? "another" : null, queued: queued));
        Assert.True(invitation.Closed);
        Assert.Empty(_provider.Requests);
        Assert.DoesNotContain(_host.Store.Messages(id), m => m.Content == text);
        if (change.StartsWith("queue", StringComparison.Ordinal)) Assert.Single(_host.Store.QueuedInputs(id));
    }

    [Fact]
    public async Task LiveReplyQueueArrivalDuringProviderPreparationBlocksFirstAppend()
    {
        var id = _host.CreateChat().Id;
        using var host = new AgentHost(_profile, _ =>
        {
            _host.Store.EnqueueInput(id, "late arrival", []);
            return _provider;
        });
        using var share = host.ArmLiveReply(id);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            host.SendAsync(id, "not selected", LiveCallbacks(share), cancellationToken: Token));
        Assert.True(share.Closed);
        Assert.Empty(host.Store.Messages(id));
        Assert.Equal("late arrival", Assert.Single(host.Store.QueuedInputs(id)).Text);
        Assert.Empty(_provider.Requests);
    }

    [Theory]
    [InlineData("message")]
    [InlineData("expanded")]
    [InlineData("filename")]
    [InlineData("contents")]
    public async Task LiveReplyInvitationsCannotEnterDirectMessagesOrTextAttachments(string medium)
    {
        var id = _host.CreateChat().Id;
        using var share = _host.ArmLiveReply(id);
        string input = "copied " + share.Invitation + ".";
        string text = medium switch
        {
            "message" => input, "expanded" => "original" + AttachedContext.Marker + input, _ => "attachment"
        };
        ChatAttachment[]? files = medium switch
        {
            "filename" => [new(input, "text/plain", "b2s=")],
            "contents" => [new("plain.md", "text/markdown", Convert.ToBase64String(Encoding.UTF8.GetBytes(input)))],
            _ => null
        };
        var error = await Assert.ThrowsAsync<ArgumentException>(() => _host.SendAsync(id, text, attachments: files,
            cancellationToken: Token));
        Assert.DoesNotContain(share.Invitation, error.ToString());
        Assert.Empty(_host.Store.Messages(id));
        Assert.Empty(_routes);
    }
}
