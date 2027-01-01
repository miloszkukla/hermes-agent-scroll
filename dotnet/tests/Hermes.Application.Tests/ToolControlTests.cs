using Hermes.Core;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private Task<ToolControlReport> ToolControl(string text, ApprovalHandler? approval = null, string? id = null) =>
        _host.ReviewToolControlsAsync(ToolControlCommand.Parse(text), id, _workspace, approval, token: Token);

    [Fact]
    public async Task ToolControlsReviewOnlyChangedGroupsAndPreserveTemporaryLaunchArguments()
    {
        var saved = _profile.Load() with
        {
            Model = "stored-model", Vision = true, DisabledToolsets = Toolset.Mcp | Toolset.Web,
            Instructions = "private prompt", ReadProjectFiles = true
        };
        _host.Configure(saved);
        var temporary = saved with { Model = "live-model", Vision = false, ReadProjectFiles = false };
        _host.ConfigureTemporary(temporary, "not-in-the-review");
        int approvals = 0;
        var change = await ToolControl("/tools enable mcp files", (request, _) =>
        {
            approvals++;
            Assert.Equal("change_toolsets", request.ToolName);
            Assert.Contains(_profile.Name, request.Details);
            Assert.Contains("mcp    disabled → enabled", request.Details);
            Assert.Contains("future turns", request.Details);
            Assert.DoesNotContain("files    ", request.Details);
            Assert.DoesNotContain("private prompt", request.Details);
            Assert.DoesNotContain("not-in-the-review", request.Details);
            Assert.Equal(saved, _profile.Load());
            Assert.Equal(temporary, _host.Settings);
            return Task.FromResult(true);
        });
        Assert.True(change.Changed);
        Assert.Equal(1, approvals);
        Assert.Equal(saved with { DisabledToolsets = Toolset.Web }, _profile.Load());
        Assert.Equal(temporary with { DisabledToolsets = Toolset.Web }, _host.Settings);
        Assert.Empty(_provider.Requests);
        Assert.Empty(_host.Store.List());
    }

    [Fact]
    public async Task ToolControlsNoOpDeclineMissingReviewAndCancellationNeverPublish()
    {
        var initial = _host.Settings;
        var saved = _profile.Load();
        Assert.False((await ToolControl("/tools enable terminal", (_, _) => throw new InvalidOperationException())).Changed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ToolControl("/tools disable terminal"));
        var denied = await ToolControl("/tools disable terminal", (_, _) => Task.FromResult(false));
        Assert.False(denied.Changed);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var command = ToolControlCommand.Parse("/tools disable terminal");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _host.ReviewToolControlsAsync(command, null,
            _workspace, (_, _) =>
            {
                lifetime.Cancel();
                return Task.FromResult(true);
            }, token: lifetime.Token));
        Assert.Equal(initial, _host.Settings);
        Assert.Equal(saved, _profile.Load());
    }

    [Theory]
    [InlineData("temporary groups")]
    [InlineData("read-only")]
    [InlineData("saved chat-only")]
    [InlineData("paused")]
    [InlineData("api")]
    public async Task ToolControlsRefuseToOverrideTighterOrPinnedPolicy(string reason)
    {
        _host.Configure(_host.Settings with { DisabledToolsets = Toolset.Files });
        switch (reason)
        {
            case "temporary groups":
                _host.ConfigureTemporary(_host.Settings with { DisabledToolsets = Toolset.Files | Toolset.Terminal });
                break;
            case "read-only":
                _host.ConfigureTemporary(_host.Settings with { Access = AccessMode.ReadOnly });
                break;
            case "saved chat-only":
                _host.Configure(_host.Settings with { Access = AccessMode.Chat });
                _host.ConfigureTemporary(_host.Settings with { Access = AccessMode.Ask });
                break;
            case "paused": _host.Pause.Engage(); break;
        }
        using var pin = reason == "api" ? _host.PinApiSettings(_host.Settings, ["fixture-key"]) : null;
        var initial = _host.Settings;
        var saved = _profile.Load();
        int calls = 0;
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => ToolControl("/tools enable files", (_, _) =>
        {
            calls++;
            return Task.FromResult(true);
        }));
        Assert.Equal(0, calls);
        Assert.Equal(initial, _host.Settings);
        Assert.Equal(saved, _profile.Load());
    }

    [Theory]
    [InlineData("disk")]
    [InlineData("same bytes")]
    [InlineData("client")]
    [InlineData("paused")]
    [InlineData("archive")]
    [InlineData("api")]
    public async Task ToolControlsRecheckPolicyLeaseAndChatAfterReview(string reason)
    {
        _host.Configure(_host.Settings);
        var initial = _host.Settings;
        var session = _host.CreateInteractiveChat(workspace: _workspace);
        IDisposable? api = null;
        int approvals = 0;
        try
        {
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => ToolControl("/tools disable files", (_, _) =>
            {
                approvals++;
                switch (reason)
                {
                    case "disk": _profile.Save(initial with { Model = "changed" }); break;
                    case "same bytes": _profile.Save(initial); break;
                    case "client": _host.ConfigureTemporary(initial with { Model = "changed" }); break;
                    case "paused": _host.Pause.Engage(); break;
                    case "archive": _host.Store.Archive(session.Id, true); break;
                    case "api": api = _host.PinApiSettings(initial, ["fixture-key"]); break;
                }
                return Task.FromResult(true);
            }, session.Id));
        }
        finally { api?.Dispose(); }
        Assert.Equal(1, approvals);
        Assert.Equal(initial.DisabledToolsets, _host.Settings.DisabledToolsets);
        Assert.Equal(initial.DisabledToolsets, _profile.Load().DisabledToolsets);
        if (reason == "disk") Assert.Equal("changed", _profile.Load().Model);
    }

    [Fact]
    public async Task ToolControlsCompetingReviewsCannotOverwriteOneAnother()
    {
        _host.Configure(_host.Settings);
        using var other = new AgentHost(_profile);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ToolControl("/tools disable files", async (_, ct) =>
        {
            var result = await other.ReviewToolControlsAsync(ToolControlCommand.Parse("/tools disable memory"),
                null, _workspace, Allow, token: ct);
            Assert.True(result.Changed);
            return true;
        }));
        Assert.True(_host.Settings.Allows(Toolset.Memory));
        Assert.Equal(Toolset.Memory, _profile.Load().DisabledToolsets);
        var report = await ToolControl("/reload");
        Assert.Contains("Saved settings differ", report.Body);
        Assert.Contains("Disabled on disk    memory", report.Body);
        Assert.True(_host.Settings.Allows(Toolset.Memory));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ToolControl("/tools disable files", Allow));
    }

    [Fact]
    public async Task ToolControlsInvalidatePriorQueueReviewWithoutLosingOrSendingThePrompt()
    {
        var chat = _host.CreateInteractiveChat(workspace: _workspace);
        var settings = _host.Settings;
        var queued = _host.Store.EnqueueInput(chat.Id, "Preserve my message", []);
        var change = await ToolControl("/tools disable files", Allow, chat.Id);
        Assert.True(change.Changed);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _host.SendAsync(chat.Id, queued.Text, cancellationToken: Token, expectedSettings: settings,
                queued: new(queued.Id, chat.Model, chat.Workspace, [queued.Id])));
        Assert.Contains("configuration changed", refused.Message);
        Assert.Empty(_provider.Requests);
        Assert.Empty(_host.Store.Messages(chat.Id));
        Assert.Equal(queued.Text, Assert.Single(_host.Store.QueuedInputs(chat.Id)).Text);
    }

    [Fact]
    public async Task ToolControlsDelayedTurnKeepsItsExecutorAndNextTurnUsesTheNewFilter()
    {
        var target = _host.CreateInteractiveChat(workspace: _workspace);
        var idle = _host.CreateInteractiveChat(workspace: _workspace);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(30));
        var active = Signal();
        var resume = Signal();
        _provider.Respond = async (rows, token) =>
        {
            if (rows[^1].Content != "delayed") return new("assistant", "Done");
            active.TrySetResult();
            await resume.Task.WaitAsync(token);
            return new("assistant", "", [new ToolCall("write", "write_file", """{"path":"test.md","content":"safe"}""")]);
        };
        var reviews = new List<string>();
        var callbacks = new TurnCallbacks(Approve: (review, _) =>
        {
            reviews.Add(review.ToolName);
            return Task.FromResult(true);
        });
        var turn = _host.SendAsync(target.Id, "delayed", callbacks, cancellationToken: lifetime.Token);
        await active.Task.WaitAsync(lifetime.Token);
        try
        {
            Assert.Contains("write_file", Assert.Single(_provider.Requests).Tools);
            await Assert.ThrowsAsync<InvalidOperationException>(() => ToolControl("/tools disable files", Allow, target.Id));
            var changed = await ToolControl("/tools disable files", Allow, idle.Id);
            Assert.True(changed.Changed);
            Assert.False(turn.IsCompleted);
            Assert.Empty(reviews);
        }
        finally { resume.TrySetResult(); }
        await turn;
        Assert.Equal("write_file", Assert.Single(reviews));
        Assert.Equal("safe", File.ReadAllText(Path.Combine(_workspace, "test.md")));
        var original = Assert.Single(_host.Checkpoints(target.Id));
        await _host.SendAsync(target.Id, "Next", callbacks, cancellationToken: Token);
        Assert.DoesNotContain(_provider.Requests.Last().Tools, name => Toolsets.Group(name) == Toolset.Files);
        Assert.Equal(original, Assert.Single(_host.Checkpoints(target.Id)));
        Assert.True((await ToolControl("/tools enable files", Allow, idle.Id)).Changed);
        await _host.SendAsync(target.Id, "Again", callbacks, cancellationToken: Token);
        Assert.Contains("write_file", _provider.Requests.Last().Tools);
        Assert.Equal(original, Assert.Single(_host.Checkpoints(target.Id)));
    }
}
