using System.Collections.Concurrent;
using System.Text;
using Hermes.Core;
using Hermes.Runtime;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests : IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesHost-");
    private readonly Profile _profile;
    private readonly string _workspace;
    private readonly AgentHost _host;
    private readonly ScriptedProvider _provider = new();
    private readonly ConcurrentQueue<ProviderOptions> _routes = new();

    public AgentHostTests()
    {
        _workspace = _root.CreateSubdirectory("project").FullName;
        _profile = new Profile(_root.FullName);
        _host = new AgentHost(_profile, options =>
        {
            _routes.Enqueue(options);
            return _provider;
        }, _channels);
        _host.Configure(new Preferences { Model = "local" });
    }

    public void Dispose()
    {
        _host.Dispose();
        _root.Delete(true);
    }

    private sealed class ScriptedProvider : IChatProvider
    {
        internal readonly ConcurrentQueue<(IReadOnlyList<ChatMessage> Messages, string[] Tools)> Requests = new();
        internal Func<IReadOnlyList<ChatMessage>, CancellationToken, Task<ChatMessage>> Respond =
            (_, _) => Task.FromResult(new ChatMessage("assistant", "Done"));

        public async Task<ChatMessage> CompleteAsync(IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools, Action<string> onText, Action<TokenUsage>? onUsage = null,
            CancellationToken cancellationToken = default)
        {
            Requests.Enqueue((messages, tools.Select(t => t.Name).ToArray()));
            var response = await Respond(messages, cancellationToken);
            onText(response.Content);
            onUsage?.Invoke(new TokenUsage(15, 5));
            return response;
        }
    }

    private void RequestTool(string name, string args) => _provider.Respond = (messages, _) =>
        Task.FromResult(messages[^1].Role == "tool"
            ? new ChatMessage("assistant", "After tool")
            : new ChatMessage("assistant", "", [new ToolCall("call1", name, args)]));

    private static Task<bool> Allow(ApprovalRequest request, CancellationToken token) => Task.FromResult(true);

    [Fact]
    public async Task BoardRunsUseOnlyTheApprovedPromptAndRequireReview()
    {
        var board = _host.Board;
        var parent = board.Create("Collect notes");
        board.Transition(parent.Id, "done", "Windows and Linux packages");
        var task = board.Create("Review the release", parents: [parent.Id]);
        var child = board.Create("Publish", parents: [task.Id]);
        board.Comment(task.Id, "Prioritize Linux");
        _profile.SaveIdentity("private identity", null);
        File.WriteAllText(Path.Combine(_workspace, "AGENTS.md"), "private instructions");
        Assert.Null(await _host.RunBoardTaskAsync(task.Id, _workspace, (_, _) => Task.FromResult(false), Token));
        Assert.Empty(_host.Store.List());
        Assert.Empty(_provider.Requests);
        var result = await _host.RunBoardTaskAsync(task.Id, _workspace, (request, _) =>
        {
            Assert.Contains("Windows and Linux packages", request.Details);
            Assert.Contains("Prioritize Linux", request.Details);
            Assert.Contains(_workspace, request.Details);
            return Task.FromResult(true);
        }, Token);
        Assert.NotNull(result);
        Assert.True(result.SentForReview);
        Assert.Equal("review", board.Details(task.Id).Task.Status);
        Assert.Equal("todo", board.Details(child.Id).Task.Status);
        var payload = Assert.Single(_provider.Requests);
        Assert.Equal(["read_file", "search_files"], payload.Tools.Order());
        Assert.DoesNotContain(payload.Messages, m => m.Content.Contains("private", StringComparison.OrdinalIgnoreCase) &&
            (m.Content.Contains("private identity") || m.Content.Contains("private instructions")));
        Assert.Contains(result.SessionId, board.Details(task.Id).Task.Result);
        Assert.Equal("Done", _host.Store.Messages(result.SessionId)[^1].Content);
        board.Transition(task.Id, "done");
        Assert.Equal("ready", board.Details(child.Id).Task.Status);
    }

    [Fact]
    public async Task BoardRunCannotExecuteAfterAnEditDuringApproval()
    {
        var board = _host.Board;
        var task = board.Create("Prepare a report");
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.RunBoardTaskAsync(task.Id, null, (_, _) =>
        {
            board.Update(task.Id, body: "A new body");
            return Task.FromResult(true);
        }, Token));
        Assert.Empty(_provider.Requests);
        Assert.Empty(_host.Store.List());
        Assert.Equal("ready", board.Details(task.Id).Task.Status);
    }

    [Fact]
    public async Task NewBoardOwnerCannotBeOverwrittenByAnEarlierRun()
    {
        var board = _host.Board;
        var task = board.Create("Analyze the release");
        _provider.Respond = (_, _) =>
        {
            board.Transition(task.Id, "ready");
            board.Transition(task.Id, "running");
            return Task.FromResult(new ChatMessage("assistant", "Late answer"));
        };
        var result = await _host.RunBoardTaskAsync(task.Id, null, Allow, Token);
        Assert.NotNull(result);
        Assert.False(result.SentForReview);
        Assert.Empty(Assert.Single(_provider.Requests).Tools);
        Assert.Equal("running", board.Details(task.Id).Task.Status);
        Assert.Null(board.Details(task.Id).Task.Result);
    }

    [Fact]
    public async Task CancelledBoardWorkReturnsToReadyWithoutRetry()
    {
        var task = _host.Board.Create("Schedule an audit");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        _provider.Respond = (_, token) =>
        {
            stop.Cancel();
            return Task.FromCanceled<ChatMessage>(token);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _host.RunBoardTaskAsync(task.Id, null, Allow, stop.Token));
        Assert.Single(_provider.Requests);
        Assert.Equal("ready", _host.Board.Details(task.Id).Task.Status);
    }

    [Fact]
    public void IdentityChangesAreAtomicAndRespectAnotherEditor()
    {
        Assert.Null(_profile.ReadIdentity());
        _profile.SaveIdentity("Researcher", null);
        Assert.Throws<IOException>(() => _profile.SaveIdentity("Stale", null));
        Assert.Equal("Researcher", _profile.ReadIdentity());
        Assert.Throws<InvalidDataException>(() => _profile.SaveIdentity(new string('x', 1024 * 1024 + 1), "Researcher"));
        _profile.SaveIdentity(null, "Researcher");
        Assert.False(File.Exists(_profile.IdentityPath));
    }

    [Fact]
    public void StoredCatchUpSettingControlsScheduler()
    {
        _host.Configure(_host.Settings with { CatchUpMissed = false });
        Assert.False(_host.Routines.CatchUpMissed);
        using var second = new AgentHost(_profile);
        Assert.False(second.Routines.CatchUpMissed);
    }

    [Fact]
    public async Task OperatorStatusAndStopAreIsolatedToTheOriginatingChat()
    {
        var chat = _host.CreateChat(workspace: _workspace);
        var other = _host.CreateChat(workspace: _workspace);
        RequestTool("todo_list", """{"todos":[{"id":"one","content":"Write a report","status":"in_progress"}]}""");
        await _host.SendAsync(chat.Id, "Plan", new(Approve: Allow), cancellationToken: Token);
        Assert.Equal("Write a report", Assert.Single(_host.Activity(chat.Id).Plan).Content);
        Assert.Empty(_host.Activity(other.Id).Plan);
        if (OperatingSystem.IsWindows()) return;
        RequestTool("terminal", """{"command":"echo 'prepared' && sleep 45","background":true}""");
        await _host.SendAsync(chat.Id, "Start", new(Approve: Allow), cancellationToken: Token);
        var job = Assert.Single(_host.Activity(chat.Id).Processes);
        Assert.Equal("running", job.Status);
        Assert.Empty(_host.Activity(other.Id).Processes);
        Assert.Throws<KeyNotFoundException>(() => _host.ProcessOutput(other.Id, job.SessionId));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => _host.StopProcessAsync(other.Id, job.SessionId, Token));
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (_host.ProcessOutput(chat.Id, job.SessionId).Text.Length == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(20, Token);
        Assert.Contains("prepared", _host.ProcessOutput(chat.Id, job.SessionId).Text);
        await _host.StopProcessAsync(chat.Id, job.SessionId, Token);
        Assert.Equal("killed", Assert.Single(_host.Activity(chat.Id).Processes).CompletionReason);
        _host.ReleaseChat(chat.Id);
        Assert.Empty(_host.Activity(chat.Id).Processes);
        Assert.Equal("Write a report", Assert.Single(_host.Activity(chat.Id).Plan).Content);
    }

    [Fact]
    public async Task DisabledToolsAreNeitherOfferedNorDispatched()
    {
        _host.Configure(_host.Settings with
        {
            DisabledToolsets = Toolsets.Parse("Terminal,Board, Skills,Memory,Delegation")
        });
        var id = _host.CreateChat(workspace: _workspace).Id;
        bool approved = false;
        RequestTool("terminal", """{"command":"echo unavailable"}""");
        await _host.SendAsync(id, "try disabled", new(Approve: (_, _) =>
        {
            approved = true;
            return Task.FromResult(false);
        }), cancellationToken: Token);
        Assert.False(approved);
        var first = _provider.Requests.First();
        Assert.Contains("read_file", first.Tools);
        Assert.Contains("write_file", first.Tools);
        Assert.DoesNotContain("terminal", first.Tools);
        Assert.DoesNotContain("memory", first.Tools);
        Assert.DoesNotContain("kanban_list", first.Tools);
        Assert.DoesNotContain("delegate_task", first.Tools);
        Assert.DoesNotContain("skill_view", first.Tools);
        Assert.DoesNotContain("Available skills.", first.Messages[0].Content);
        Assert.Equal(_host.Settings.DisabledToolsets, _profile.Load().DisabledToolsets);
        Assert.True(Assert.Single(_host.Store.Messages(id), m => m.Role == "tool").IsError);
    }

    [Fact]
    public async Task AllToolsetsDisabledStillSupportsChat()
    {
        _host.Configure(_host.Settings with { DisabledToolsets = Toolset.All });
        var id = _host.CreateChat(workspace: _workspace).Id;
        await _host.SendAsync(id, "chat", new(Approve: Allow), cancellationToken: Token);
        Assert.Empty(_provider.Requests.First().Tools);
        Assert.Throws<ArgumentException>(() => Toolsets.Parse("files,missing"));
        Assert.Throws<ArgumentException>(() => Toolsets.Parse("123"));
        Assert.Throws<ArgumentException>(() => _host.Configure(_host.Settings with { DisabledToolsets = (Toolset)500000 }));
    }

    [Fact]
    public void RestoringTabsDoesNotOverwriteProviderChangesMadeByAnotherProcess()
    {
        using var cli = new AgentHost(_profile);
        var chat = _host.CreateChat();
        cli.Configure(cli.Settings with { Model = "other", BaseUrl = "http://localhost:1234/v1" });
        _host.RememberSession(chat.Id);
        Assert.Equal("other", _profile.Load().Model);
        Assert.Equal(chat.Id, _profile.Load().LastSession);
        Assert.Equal("local", _host.Settings.Model);
        Assert.Throws<InvalidOperationException>(() => _host.Configure(_host.Settings with { Access = AccessMode.Chat }));
        cli.Configure(cli.Settings with { Vision = true });
        Assert.True(_profile.Load().Vision);
        Assert.Equal(chat.Id, _profile.Load().LastSession);
    }

    [Fact]
    public async Task RedirectReachesNextProviderRequestAndDurableTranscriptOnce()
    {
        using var inbox = new TurnSteering();
        Task<ChatMessage?>? receipt = null;
        var id = _host.CreateChat().Id;
        _provider.Respond = (rows, _) =>
        {
            if (rows[^1].Content == "start") Assert.True(inbox.TrySubmit("correct", out receipt));
            return Task.FromResult(new ChatMessage("assistant", "reply " + rows[^1].Content));
        };
        var response = await _host.SendAsync(id, "start", new(Steering: inbox), cancellationToken: Token);
        Assert.Equal("reply correct", response.Content);
        Assert.Equal(["start", "reply start", "correct", "reply correct"], _host.Store.Messages(id).Skip(1).Select(r => r.Content));
        Assert.Equal(_host.Store.Messages(id)[3], await receipt!);
        Assert.False(inbox.TrySubmit("late", out _));
        var totals = _host.Store.Usage().Models.Single();
        Assert.Equal("local", totals.Model);
        Assert.Equal(2, totals.Requests);
        Assert.Equal(30, totals.Totals.InputTokens);
    }

    [Fact]
    public async Task EarlyValidationFailureReleasesInputWaiters()
    {
        using var inbox = new TurnSteering();
        Assert.True(inbox.TrySubmit("draft", out var pending));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            _host.SendAsync("unknown", "bad turn", new(Steering: inbox), cancellationToken: Token));
        Assert.True(pending.IsCompletedSuccessfully);
        Assert.Null(await pending);
    }

    [Fact]
    public async Task RestoreRequiresPermissionAndTheOriginalConversation()
    {
        RequestTool("write_file", """{"path":"restore.md","content":"new"}""");
        var id = _host.CreateChat(workspace: _workspace).Id;
        var other = _host.CreateChat(workspace: _workspace).Id;
        await _host.SendAsync(id, "write", new(Approve: Allow), cancellationToken: Token);
        var entry = Assert.Single(_host.Checkpoints(id));
        Assert.Empty(_host.Checkpoints(other));
        Assert.True((await _host.RestoreAsync(other, entry.Id, Allow, Token)).IsError);
        Assert.True((await _host.RestoreAsync(id, entry.Id, (_, _) => Task.FromResult(false), Token)).IsError);
        var path = Path.Combine(_workspace, "restore.md");
        Assert.Equal("new", File.ReadAllText(path));
        var restored = await _host.RestoreAsync(id, entry.Id, Allow, Token);
        Assert.False(restored.IsError, restored.Content);
        Assert.False(File.Exists(path));
        Assert.Empty(_host.Checkpoints(id));
    }

    [Fact]
    public async Task RevokingToolAccessReleasesOldCheckpoints()
    {
        RequestTool("write_file", """{"path":"created.md","content":"one"}""");
        var id = _host.CreateChat(workspace: _workspace).Id;
        await _host.SendAsync(id, "write", new(Approve: Allow), cancellationToken: Token);
        var entry = Assert.Single(_host.Checkpoints(id));
        _host.Configure(_host.Settings with { Access = AccessMode.ReadOnly });
        Assert.Empty(_host.Checkpoints(id));
        Assert.True((await _host.RestoreAsync(id, entry.Id, Allow, Token)).IsError);
        Assert.True(File.Exists(Path.Combine(_workspace, "created.md")));
    }

    [Fact]
    public async Task TurnPersistsStableRowsAndPinsSystemInstructionsAcrossRestart()
    {
        File.WriteAllText(Path.Combine(_workspace, "AGENTS.md"), "Use four spaces.");
        _host.Configure(_host.Settings with { Instructions = "Explain your tests." });
        var session = _host.CreateChat(workspace: _workspace);
        var published = new List<ChatMessage>();
        var callbacks = new TurnCallbacks(row =>
        {
            Assert.True(row.Sequence > 0);
            Assert.Equal(row, _host.Store.Messages(session.Id).Last());
            published.Add(row);
        });
        var result = await _host.SendAsync(session.Id, " Build\n this   project ", callbacks, cancellationToken: Token);
        Assert.Equal(result, published.Last());
        Assert.Equal(["user", "assistant"], published.Select(row => row.Role));
        var title = _host.Store.Get(session.Id)!.Title;
        Assert.Equal("Build this project", title);
        var prompt = _provider.Requests.First().Messages.First();
        Assert.Equal("system", prompt.Role);
        Assert.Contains("Use four spaces.", prompt.Content);
        Assert.Contains("Explain your tests.", prompt.Content);

        File.WriteAllText(Path.Combine(_workspace, "AGENTS.md"), "Use tabs.");
        using var restored = new AgentHost(new Profile(_root.FullName), _ => _provider);
        await restored.SendAsync(session.Id, "What happened?", cancellationToken: Token);
        var second = _provider.Requests.Last().Messages;
        Assert.Equal(["system", "user", "assistant", "user"], second.Select(m => m.Role));
        Assert.Equal(prompt.Content, second.First().Content);
        Assert.Equal(30, restored.Store.Get(session.Id)!.InputTokens);
        Assert.Equal(10, restored.Store.Get(session.Id)!.OutputTokens);
        Assert.Equal(5, restored.Store.Messages(session.Id).Count);
        Assert.Equal(title, restored.Store.Get(session.Id)!.Title);
    }

    [Fact]
    public async Task SessionLeasePreventsConcurrentTurnsAndDeletionButDoesNotBlockOtherChats()
    {
        var session = _host.CreateChat();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _provider.Respond = async (rows, token) =>
        {
            if (rows.Last().Content == "wait")
            {
                entered.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            return new("assistant", "Finished");
        };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var first = _host.SendAsync(session.Id, "wait", cancellationToken: stop.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        using var second = new AgentHost(_profile, _ => _provider);
        try
        {
            await Assert.ThrowsAsync<IOException>(() => second.SendAsync(session.Id, "conflict", cancellationToken: Token));
            Assert.Throws<IOException>(() => second.DeleteChat(session.Id));
            var other = await second.SendAsync(second.CreateChat().Id, "next", cancellationToken: Token);
            Assert.Equal("Finished", other.Content);
        }
        finally { await stop.CancelAsync(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        var resumed = await second.SendAsync(session.Id, "resume", cancellationToken: Token);
        Assert.Equal("Finished", resumed.Content);
        Assert.DoesNotContain(_host.Store.Messages(session.Id), m => m.Content == "conflict");
    }

    [Fact]
    public async Task TemporaryKeyAndOneShotRouteAreNeverPersistedOrTransferred()
    {
        var settings = _host.Settings with { KeyVariable = "MISSING_" + Guid.NewGuid().ToString("N") };
        var secret = "temporary-" + Guid.NewGuid().ToString("N");
        _host.Configure(settings, secret);
        var chat = _host.CreateChat();
        _host.Configure(settings with { LastSession = chat.Id });
        _host.ValidateModel(chat.Model);
        await _host.SendAsync(chat.Id, "This turn only", cancellationToken: Token, modelOverride: "special");
        Assert.Equal(secret, _routes.First().ApiKey);
        Assert.Equal("special", _routes.First().Model);
        Assert.Equal("local", _host.Store.Get(chat.Id)!.Model);
        Assert.DoesNotContain(secret, File.ReadAllText(_profile.SettingsPath));
        Assert.DoesNotContain(secret, _host.Store.ExportJson(chat.Id));
        using var restored = new AgentHost(_profile);
        Assert.Throws<InvalidOperationException>(() => restored.ValidateModel("local"));
        _host.Configure(settings with { BaseUrl = "http://127.0.0.1:2345/v1" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.SendAsync(chat.Id, "next", cancellationToken: Token));
        Assert.Single(_routes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ApprovalIsPerOperationAndOnlyCommittedCallsReachTheFilesystem(bool allow)
    {
        var session = _host.CreateChat(workspace: _workspace);
        var path = Path.Combine(_workspace, "result.md");
        RequestTool("write_file", """{"path":"result.md","content":"new result"}""");
        int asks = 0;
        var callbacks = new TurnCallbacks(Approve: (request, _) =>
        {
            Assert.Equal("write_file", request.ToolName);
            Assert.Contains("result.md", request.Details + request.Description);
            Assert.False(File.Exists(path));
            Assert.Single(_host.Store.Messages(session.Id).Last().ToolCalls!);
            asks++;
            return Task.FromResult(allow);
        });
        await _host.SendAsync(session.Id, "Write report", callbacks, cancellationToken: Token);
        Assert.Equal(1, asks);
        Assert.Equal(allow, File.Exists(path));
        var rows = _host.Store.Messages(session.Id);
        Assert.Equal(["system", "user", "assistant", "tool", "assistant"], rows.Select(m => m.Role));
        Assert.Equal(!allow, rows[3].IsError);
        Assert.Equal(rows[2].ToolCalls![0].Id, rows[3].ToolCallId);
        Assert.Equal("After tool", rows[4].Content);
    }

    [Theory]
    [InlineData(AccessMode.Chat, false, false)]
    [InlineData(AccessMode.Ask, true, false)]
    [InlineData(AccessMode.ReadOnly, false, false)]
    [InlineData(AccessMode.Ask, false, true)]
    public async Task RestrictedSessionsCannotEscalateByGuessingToolNames(AccessMode mode, bool unattended, bool workspaceOnly)
    {
        var session = _host.CreateChat(workspace: _workspace);
        _host.Configure(_host.Settings with { Instructions = "Private identity." });
        File.WriteAllText(Path.Combine(_workspace, "AGENTS.md"), "Workspace instructions for interactive chats only.");
        RequestTool("terminal", """{"command":"echo simulated"}""");
        int prompts = 0;
        await _host.SendAsync(session.Id, "Try it", new(Approve: (_, _) => Task.FromResult(++prompts > 0)),
            cancellationToken: Token, unattended: unattended, accessOverride: mode, workspaceOnly: workspaceOnly,
            expectedWorkspace: _workspace);
        Assert.Equal(0, prompts);
        var request = _provider.Requests.First();
        Assert.DoesNotContain("terminal", request.Tools);
        Assert.DoesNotContain("session_search", request.Tools);
        Assert.DoesNotContain("memory", request.Tools);
        if (mode == AccessMode.Chat) Assert.Empty(request.Tools);
        else Assert.Contains("read_file", request.Tools);
        if (workspaceOnly)
        {
            Assert.DoesNotContain("Private identity.", request.Messages[0].Content);
            Assert.DoesNotContain("Workspace instructions for interactive chats only.", request.Messages[0].Content);
            Assert.DoesNotContain("skills_list", request.Tools);
            Assert.Contains("write_file", request.Tools);
        }
        Assert.True(_host.Store.Messages(session.Id)[^2].IsError);
    }

    [Fact]
    public async Task HostedConversationCannotSwitchWorkspace()
    {
        var chat = _host.CreateChat(workspace: _workspace);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _host.SendAsync(chat.Id, "Read", cancellationToken: Token, workspaceOnly: true));
        Assert.Empty(_provider.Requests);
        Assert.Empty(_host.Store.Messages(chat.Id));
    }

    [Fact]
    public async Task ClarificationPresentsChoicesAndPassesAnswerToNextRound()
    {
        RequestTool("clarify", """{"questions":[{"question":"Which?","choices":["one","two"],"multi_select":true}]}""");
        var chat = _host.CreateChat();
        var callbacks = new TurnCallbacks(Ask: (q, _) =>
        {
            Assert.Equal("Which?", q.Text);
            Assert.True(q.Multiple);
            Assert.Equal(["one", "two"], q.Choices);
            return Task.FromResult<string?>("two");
        });
        await _host.SendAsync(chat.Id, "Help", callbacks, cancellationToken: Token);
        var answer = _provider.Requests.Last().Messages.Last();
        Assert.Equal("tool", answer.Role);
        Assert.Contains("\"user_response\":\"two\"", answer.Content);
        Assert.False(answer.IsError);
    }

    [Fact]
    public async Task DelegationHasIndependentContextAndReadOnlyToolsAndAccountsForChildren()
    {
        var session = _host.CreateChat(workspace: _workspace);
        _provider.Respond = (rows, _) => Task.FromResult(rows[^1].Content switch
        {
            "Private parent prompt" => new ChatMessage("assistant", "",
                [new ToolCall("d", "delegate_task", """{"tasks":[{"goal":"Inspect A"},{"goal":"Inspect B"}]}""")]),
            _ => new ChatMessage("assistant", "Result for " + rows[^1].Content.Trim())
        });
        await _host.SendAsync(session.Id, "Private parent prompt", new(Approve: Allow), cancellationToken: Token);
        var children = _provider.Requests.Where(r => r.Messages[^1].Content.StartsWith("Inspect", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, children.Length);
        Assert.All(children, request =>
        {
            Assert.Equal(2, request.Messages.Count);
            Assert.DoesNotContain("Private parent prompt", request.Messages.First().Content);
            Assert.Contains("read_file", request.Tools);
            Assert.DoesNotContain("write_file", request.Tools);
            Assert.DoesNotContain("delegate_task", request.Tools);
        });
        Assert.Equal(4 * 15, _host.Store.Get(session.Id)!.InputTokens);
        var tool = _host.Store.Messages(session.Id)[^2];
        Assert.Contains("Result for Inspect A", tool.Content);
        Assert.Contains("Result for Inspect B", tool.Content);
    }

    [Fact]
    public async Task SubagentRouteUsesItsOwnModelAndNeverInheritsParentKey()
    {
        var route = new SubagentRoute(ProviderKind.Responses, "http://localhost:9999/v1", "reviewer", "");
        _host.Configure(_host.Settings with { Subagents = route, SubagentLimit = 1 }, "private-parent-secret");
        var session = _host.CreateChat();
        _provider.Respond = (rows, _) => Task.FromResult(rows[^1].Content switch
        {
            "Parent task" => new ChatMessage("assistant", "",
                [new ToolCall("call", "delegate_task", """{"tasks":[{"goal":"Inspect A"}]}""")]),
            _ => new ChatMessage("assistant", "Done")
        });
        var approval = new TurnCallbacks(Approve: (request, _) =>
        {
            Assert.Contains(route.BaseUrl, request.Details);
            Assert.Contains(route.Model, request.Details);
            Assert.DoesNotContain("private-parent-secret", request.Details);
            return Task.FromResult(true);
        });
        await _host.SendAsync(session.Id, "Parent task", approval, cancellationToken: Token);
        Assert.Equal(2, _routes.Count);
        Assert.Equal("private-parent-secret", _routes.First().ApiKey);
        Assert.Null(_routes.Last().ApiKey);
        Assert.Equal(route.Model, _routes.Last().Model);
        Assert.Equal(route.Protocol, _routes.Last().Kind);
        _host.Configure(_host.Settings with { SubagentLimit = 0 });
        await _host.SendAsync(session.Id, "No child tasks", approval, cancellationToken: Token);
        Assert.DoesNotContain("delegate_task", _provider.Requests.Last().Tools);
    }

    [Fact]
    public async Task CompactionRetainsOriginalHistoryAndMasksExactKey()
    {
        var secret = "exact-secret-" + Guid.NewGuid().ToString("N");
        _host.Configure(_host.Settings with { ContextWindow = 18000, OutputTokens = 1300 }, secret);
        var session = _host.CreateChat();
        var rows = new List<ChatMessage> { new("system", "Identity") };
        for (int i = 0; i < 80; i++)
        {
            rows.Add(new("user", $"Question {i} " + secret + new string('a', 250)));
            rows.Add(new("assistant", $"Answer {i} " + new string('b', 350)));
        }
        _host.Store.AppendBatch(session.Id, rows);
        var result = await _host.CompressAsync(session.Id, token: Token);
        Assert.True(result.Changed);
        Assert.NotNull(result.Summary);
        Assert.DoesNotContain(secret, result.Summary.Content);
        Assert.Equal(rows.Count, _host.Store.Messages(session.Id).Count);
        Assert.True(_host.Store.ActiveMessages(session.Id).Count < rows.Count);
        Assert.Contains(secret, _host.Store.Messages(session.Id)[7].Content);
    }

    [Fact]
    public async Task ImageInputRequiresOptInBeforeAnyDataIsStored()
    {
        var image = await Attachments.ReadAsync("capture.png", new MemoryStream([137, 80, 78, 71, 13, 10, 26, 10, 0]), Token);
        var session = _host.CreateChat();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _host.SendAsync(session.Id, "", attachments: [image], cancellationToken: Token));
        Assert.Empty(_host.Store.Messages(session.Id));
        _host.Configure(_host.Settings with { Vision = true });
        await _host.SendAsync(session.Id, "", attachments: [image], cancellationToken: Token);
        Assert.Equal("capture.png", _host.Store.Get(session.Id)!.Title);
        Assert.Equal(image, Assert.Single(_provider.Requests.Single().Messages.Last().Attachments!));
    }

    [Fact]
    public async Task AgentCanOnlyWriteApprovedBoardChanges()
    {
        RequestTool("kanban_create", """{"title":"Test import","assignee":"reviewer"}""");
        var chat = _host.CreateChat();
        await _host.SendAsync(chat.Id, "Plan", new(Approve: (_, _) => Task.FromResult(false)), cancellationToken: Token);
        Assert.Empty(_host.Board.List());
        await _host.SendAsync(chat.Id, "Plan", new(Approve: Allow), cancellationToken: Token);
        var card = Assert.Single(_host.Board.List());
        Assert.Equal("Test import", card.Title);
        Assert.Equal("reviewer", card.Assignee);
    }

    [Fact]
    public async Task WebToolsNeedOptInAndPerCallApproval()
    {
        var chat = _host.CreateChat();
        await _host.SendAsync(chat.Id, "First", new(Approve: Allow), cancellationToken: Token);
        Assert.DoesNotContain("web_extract", _provider.Requests.Last().Tools);
        File.WriteAllText(Path.Combine(_profile.Home, "web.json"), """{"enabled":true}""");
        int requests = 0;
        RequestTool("web_extract", """{"urls":["https://example.org/"]}""");
        await _host.SendAsync(chat.Id, "Next", new(Approve: (request, _) =>
        {
            requests++;
            Assert.Equal("web_extract", request.ToolName);
            return Task.FromResult(false);
        }), cancellationToken: Token);
        Assert.Contains("web_extract", _provider.Requests.Last().Tools);
        Assert.Equal(1, requests);
        Assert.True(_host.Store.Messages(chat.Id)[^2].IsError);
        await _host.SendAsync(chat.Id, "Scheduled", new(Approve: Allow), cancellationToken: Token, unattended: true);
        Assert.DoesNotContain("web_extract", _provider.Requests.Last().Tools);
    }

    [Fact]
    public async Task ScheduledJobsCreateFreshUnattendedConversations()
    {
        var routine = _host.Routines.Create(new("Review", "Inspect the files", "every 2h", Workspace: _workspace));
        await _host.Routines.RunNowAsync(routine.Id, Token);
        var chat = Assert.Single(_host.Store.List());
        Assert.Equal("Review", chat.Title);
        Assert.Equal("Done", _host.Store.Messages(chat.Id)[^1].Content);
        var request = Assert.Single(_provider.Requests);
        Assert.DoesNotContain("terminal", request.Tools);
        Assert.DoesNotContain("write_file", request.Tools);
        Assert.DoesNotContain("cronjob_manage", request.Tools);
        Assert.Contains("read_file", request.Tools);
    }
}
