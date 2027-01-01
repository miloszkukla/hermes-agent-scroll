using Hermes.Core;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private const string PlanBody = "# Improve startup\n\n1. Write a startup test.\n2. Measure the baseline.";

    [Theory]
    [InlineData(true, AccessMode.Ask)]
    [InlineData(false, AccessMode.Ask)]
    [InlineData(true, AccessMode.ReadOnly)]
    public async Task ProjectPlanReadsTextAndOnlyPublishesTheApprovedDocument(bool consent, AccessMode mode)
    {
        _host.Configure(_host.Settings with { Access = mode, AutoReview = true });
        var chat = _host.CreateChat(workspace: _workspace);
        _host.Store.Append(chat.Id, new("system", "omitted system row"));
        _host.Store.Append(chat.Id, new("user", "Improve startup"));
        _host.Store.Append(chat.Id, new("tool", "omitted tool row", ToolCallId: "tool", ToolName: "read_file"));
        _host.Store.Append(chat.Id, new("assistant", "Discuss cold startup", Reasoning: "omitted thoughts"));
        var before = _host.Store.Messages(chat.Id);
        File.WriteAllText(Path.Combine(_workspace, "start.md"), "Startup marker");
        _provider.Respond = (messages, _) =>
        {
            if (messages[^1].Role != "tool")
            {
                Assert.Contains("Infer the task", messages[^1].Content);
                Assert.Contains("Improve startup", messages[^1].Content);
                Assert.Contains("Discuss cold startup", messages[^1].Content);
                Assert.DoesNotContain(messages, m => m.Content.Contains("omitted ") || m.Reasoning != null);
                return Task.FromResult(new ChatMessage("assistant", "", [new("inspect", "read_file", """{"path":"start.md"}""")]));
            }
            Assert.Contains("Startup marker", messages[^1].Content);
            return Task.FromResult(new ChatMessage("assistant", PlanBody));
        };
        int approvals = 0, charged = 0;
        var result = await _host.PlanAsync(chat.Id, null, new TurnCallbacks(
            Committed: _ => Assert.Fail("Planning may not append to chat."),
            Delta: _ => Assert.Fail("Private tool text must not stream to the chat."),
            Approve: (request, _) =>
            {
                Assert.Equal("save_plan", request.ToolName);
                Assert.Contains(Path.Combine(_workspace, ".hermes", "plans"), request.Description);
                Assert.Equal(PlanBody, request.Details);
                Assert.False(Directory.Exists(Path.Combine(_workspace, ".hermes")));
                approvals++;
                return Task.FromResult(consent);
            }, Usage: _ => charged++), Token, "large");
        Assert.All(_routes, options => Assert.Equal("large", options.Model));
        Assert.All(_provider.Requests, request => Assert.Equal(["read_file", "search_files"], request.Tools.Order()));
        Assert.Equal(2, charged);
        Assert.Equal(30, _host.Store.Get(chat.Id)!.InputTokens);
        Assert.Equal(before, _host.Store.Messages(chat.Id));
        Assert.Equal(mode == AccessMode.ReadOnly ? 0 : 1, approvals);
        Assert.False(result.Clarification);
        Assert.Equal(PlanBody, result.Markdown);
        Assert.DoesNotContain(PlanBody, result.ToString());
        if (mode == AccessMode.Ask && consent)
        {
            Assert.NotNull(result.Path);
            Assert.Equal(PlanBody, File.ReadAllText(result.Path));
            Assert.Equal(".md", Path.GetExtension(result.Path));
        }
        else
        {
            Assert.Null(result.Path);
            Assert.False(Directory.Exists(Path.Combine(_workspace, ".hermes")));
        }
    }

    [Theory]
    [InlineData("write_file")]
    [InlineData("execute_code")]
    [InlineData("terminal")]
    [InlineData("memory")]
    [InlineData("skill_view")]
    [InlineData("save_plan")]
    [InlineData("delegate_task")]
    public async Task ProjectPlanRejectsInventedWriteAndPrivateTools(string name)
    {
        var chat = _host.CreateChat(workspace: _workspace);
        _provider.Respond = (messages, _) =>
        {
            if (messages[^1].Role != "tool")
                return Task.FromResult(new ChatMessage("assistant", "", [new("malicious", name, """{"path":"oops.md","content":"miss"}""")]));
            Assert.True(messages[^1].IsError);
            return Task.FromResult(new ChatMessage("assistant", "QUESTION: Which project?"));
        };
        var result = await _host.PlanAsync(chat.Id, "Explore", new(Approve: (_, _) => throw new InvalidOperationException()), Token);
        Assert.True(result.Clarification);
        Assert.Equal("Which project?", result.Markdown);
        Assert.Null(result.Path);
        Assert.Empty(Directory.GetFileSystemEntries(_workspace));
    }

    [Theory]
    [InlineData("settings")]
    [InlineData("other process")]
    [InlineData("chat")]
    [InlineData("project")]
    [InlineData("queue")]
    [InlineData("credentials")]
    public async Task ProjectPlanRechecksIdentityAfterApproval(string change)
    {
        var chat = _host.CreateChat(workspace: _workspace);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.PlanAsync(chat.Id, "Review", new(Approve: (_, _) =>
        {
            if (change == "settings") _host.Configure(_host.Settings with { Access = AccessMode.ReadOnly });
            if (change == "credentials") _host.ConfigureTemporary(_host.Settings, "changed-private-value");
            if (change == "other process") _profile.Save(_profile.Load() with { Access = AccessMode.Chat });
            if (change == "chat") _host.Store.Append(chat.Id, new("user", "Another turn"));
            if (change == "queue") _host.Store.EnqueueInput(chat.Id, "A new input", []);
            if (change == "project")
            {
                Directory.Move(_workspace, _workspace + "-prior");
                Directory.CreateDirectory(_workspace);
            }
            return Task.FromResult(true);
        }), Token));
        Assert.Empty(Directory.GetFiles(_workspace, "*.md", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ProjectPlanCanceledApprovalStopsCleanlyAndReleasesLease()
    {
        var chat = _host.CreateChat(workspace: _workspace);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _host.PlanAsync(chat.Id, "Prepare", new(Approve: (_, _) =>
        {
            Assert.True(_host.ChatInUse(chat.Id));
            cts.Cancel();
            return Task.FromResult(true);
        }), cts.Token));
        Assert.False(_host.ChatInUse(chat.Id));
        Assert.Empty(Directory.GetFileSystemEntries(_workspace));
        Assert.Empty(_host.Store.Messages(chat.Id));
    }

    [Fact]
    public async Task ProjectPlanAvoidsProviderWhenMissingContextOrBlocked()
    {
        var chat = _host.CreateChat(workspace: _workspace);
        var result = await _host.PlanAsync(chat.Id, "", new(), Token);
        Assert.True(result.Clarification);
        await Assert.ThrowsAsync<ArgumentException>(() => _host.PlanAsync(chat.Id, "inspect @file:readme.md", new(), Token));
        _host.ConfigureTemporary(_host.Settings, "active-token-marker");
        await Assert.ThrowsAsync<ArgumentException>(() => _host.PlanAsync(chat.Id, "copy active-token-marker", new(), Token));
        _host.Configure(_host.Settings with { DisabledToolsets = Toolset.Files });
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.PlanAsync(chat.Id, "prepare", new(), Token));
        _host.Configure(_host.Settings with { DisabledToolsets = 0 });
        _host.Store.EnqueueInput(chat.Id, "waiting", []);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.PlanAsync(chat.Id, "prepare", new(), Token));
        _host.Pause.Engage("operator");
        await Assert.ThrowsAsync<DispatchPausedException>(() => _host.PlanAsync(chat.Id, "prepare", new(), Token));
        Assert.Empty(_provider.Requests);
    }

    [Theory]
    [InlineData("hidden\u202etext")]
    [InlineData("plan with active-token-marker")]
    public async Task ProjectPlanNeverPreviewsSecretsOrHiddenText(string bad)
    {
        var chat = _host.CreateChat(workspace: _workspace);
        _host.ConfigureTemporary(_host.Settings, "active-token-marker");
        _provider.Respond = (_, _) => Task.FromResult(new ChatMessage("assistant", bad));
        await Assert.ThrowsAsync<InvalidDataException>(() => _host.PlanAsync(chat.Id, "prepare",
            new(Approve: (_, _) => throw new InvalidOperationException()), Token));
        Assert.Empty(Directory.GetFileSystemEntries(_workspace));
    }
}
