using System.Text.Json;
using Hermes.Application;
using Hermes.Core;
using Hermes.Gateway;
using Hermes.Runtime;
using Microsoft.Data.Sqlite;

namespace Hermes.SessionServer.Tests;

public sealed class DelegationTests
{
    const string TaskInput = """{"tasks":[{"goal":"Review the headings","context":"draft briefing"}]}""";
    static CancellationToken Token => TestContext.Current.CancellationToken;

    static ChatMessage Delegate(string input = TaskInput) =>
        new("assistant", "", [new ToolCall("batch", "delegate_task", input)]);

    static bool Parent(ModelCall call) => call.Tools.Any(t => t.Name == "delegate_task");

    static ChatMessage Reply(ModelCall call, string input = TaskInput) =>
        call.Messages[^1].Role == "tool" ? new("assistant", "parent finished") : Delegate(input);

    static async Task Refused(string reason, Func<Task> action)
    {
        var error = await Assert.ThrowsAsync<GatewayRpcException>(action);
        Assert.Equal(reason, error.Message);
    }

    static async Task<GatewayPrompt> Request(GatewayClient viewer, Events events, string id, string submission = "first")
    {
        await viewer.SubmitAsync(id, "check the document", submission, Token);
        return (await events.NextAsync("approval.request")).Prompt!;
    }

    [Theory]
    [InlineData(false, 4, Toolset.None)]
    [InlineData(true, 0, Toolset.None)]
    [InlineData(true, 4, Toolset.Delegation)]
    [InlineData(true, 4, Toolset.Files)]
    public async Task OptInRequiresAnApprovedWorkspaceAndBothToolsets(bool workspace, int limit, Toolset disabled)
    {
        await using var api = new LocalApi();
        api.Host.Configure(api.Host.Settings with { SubagentLimit = limit, DisabledToolsets = disabled });
        await Assert.ThrowsAsync<ArgumentException>(() => api.StartAsync(workspace, allowDelegation: true));
        Assert.Empty(api.Provider.Calls);
    }

    [Fact]
    public async Task WorkerScopeExcludesProfileTreesBroadRootsAndLinkedAncestors()
    {
        await using var api = new LocalApi();
        var profiles = Path.Combine(api.Root.FullName, "profiles");
        var nested = Directory.CreateDirectory(Path.Combine(profiles, "another", "nested")).FullName;
        var roots = new List<string> { api.Root.FullName, Path.GetPathRoot(nested)!, profiles, api.Host.Profile.Home, nested };
        if (!OperatingSystem.IsWindows())
        {
            var link = Path.Combine(api.Workspace, "alias");
            Directory.CreateSymbolicLink(link, profiles);
            roots.Add(Path.Combine(link, "another", "nested"));
        }
        foreach (var root in roots)
            await Assert.ThrowsAsync<ArgumentException>(() => api.StartAsync(allowDelegation: true, workspaceOverride: root));
        Assert.Empty(api.Provider.Calls);
    }

    [Fact]
    public async Task OrdinaryWorkspaceCannotRequestDelegateToolsOrReadWorkerHistory()
    {
        await using var api = new LocalApi();
        api.Provider.Script = call => Task.FromResult(Reply(call));
        await api.StartAsync(enableWorkspace: true);
        await using var viewer = await api.ConnectAsync();
        var id = (await viewer.CreateAsync(cancellationToken: Token)).Id;
        var events = new Events(viewer);
        await viewer.SubmitAsync(id, "question", cancellationToken: Token);
        await events.NextAsync("message.complete");
        Assert.DoesNotContain(api.Provider.Calls, Parent);
        Assert.DoesNotContain(events.All, e => e.Type == "approval.request");
        Assert.True(api.Provider.Calls.Last().Messages[^1].IsError);
        await Refused("unknown_method", () => viewer.ListSubagentsAsync(id, Token));
        Assert.False(viewer.SupportsSubagents);
        await Refused("invalid_params", () => viewer.ReadSubagentTranscriptAsync(id, "worker", cancellationToken: Token));
        await Refused("unknown_method", () => viewer.RequestAsync("subagent.spawn", new { session_id = id }, Token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeclineOrPauseAtThePromptPreventsAdmissionAndCannotBeReplayed(bool pause)
    {
        await using var api = new LocalApi();
        api.Provider.Script = call => Task.FromResult(Reply(call));
        await api.StartAsync(enableWorkspace: true, allowDelegation: true);
        await using var viewer = await api.ConnectAsync();
        var events = new Events(viewer);
        var id = (await viewer.CreateAsync(cancellationToken: Token)).Id;
        var prompt = await Request(viewer, events, id);
        Assert.Contains("Additional provider charges", prompt.Text);
        Assert.Contains("Review the headings", prompt.Text);
        if (pause) api.Host.Pause.Engage("private reason");
        await viewer.RespondAsync(prompt, pause ? "once" : "deny", Token);
        await events.NextAsync("message.complete");
        var roster = await viewer.ListSubagentsAsync(id, Token);
        Assert.Empty(roster.Subagents);
        Assert.Empty(roster.Outcomes);
        Assert.Equal(2, api.Provider.Calls.Count);
        Assert.True(api.Provider.Calls.Last().Messages[^1].IsError);
        Assert.DoesNotContain("private reason", api.Provider.Calls.Last().Messages[^1].Content);
        var receipt = await viewer.SubmitAsync(id, "check the document", "first", Token);
        Assert.Equal("completed", receipt.Outcome);
        if (pause) Assert.True(api.Host.Pause.Resume());
        var next = await Request(viewer, events, id, "second");
        await Refused("generation_conflict", () => viewer.RequestAsync("approval.respond", new
        {
            session_id = id, prompt_id = prompt.Id, execution_generation = prompt.ExecutionGeneration, choice = "once"
        }, Token));
        Assert.NotEqual(prompt.Id, next.Id);
        await viewer.RespondAsync(next, "deny", Token);
        await events.NextAsync("message.complete");
        Assert.Empty((await viewer.ListSubagentsAsync(id, Token)).Outcomes);
    }

    [Fact]
    public async Task MountedOwnerReadsProgressAndOneSavedFindingWithoutPrivateProfileOrChildPrompts()
    {
        await using var api = new LocalApi();
        api.Host.Configure(api.Host.Settings with
        {
            Subagents = new SubagentRoute(ProviderKind.Responses, "http://localhost:9999/v1", "private-model", "")
        });
        await File.WriteAllTextAsync(Path.Combine(api.Workspace, "notes.md"), "internal file contents", Token);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Provider.Script = async call =>
        {
            if (Parent(call)) return Reply(call);
            if (call.Messages[^1].Role != "tool")
                return new("assistant", "", [new ToolCall("open", "read_file", """{"path":"notes.md"}""")]);
            call.Delta("unpublished child draft");
            reading.TrySetResult();
            await release.Task.WaitAsync(call.Token);
            return new("assistant", "Finding: one title. Review the headings. draft briefing. /private/name");
        };
        await api.StartAsync(enableWorkspace: true, allowDelegation: true);
        await using var viewer = await api.ConnectAsync();
        Assert.True(viewer.SupportsSubagents);
        var events = new Events(viewer);
        var id = (await viewer.CreateAsync(cancellationToken: Token)).Id;
        var estimate = await viewer.ContextBreakdownAsync(id, Token);
        Assert.Equal(7, estimate.ToolCount);
        var prompt = await Request(viewer, events, id);
        Assert.Equal(estimate.ToolCount, api.Provider.Calls.First().Tools.Count);
        Assert.Contains("scripted", prompt.Text);
        Assert.DoesNotContain("private-model", prompt.Text);
        await viewer.RespondAsync(prompt, "once", Token);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        var began = (await events.NextAsync("subagent.start")).Subagent!;
        var child = Assert.Single((await viewer.ListSubagentsAsync(id, Token)).Subagents);
        Assert.Equal(began.SubagentId, child.SubagentId);
        Assert.Equal(id, child.ParentId);
        Assert.Equal(0, child.TaskIndex);
        Assert.Equal(1, child.ToolCount);
        Assert.Equal("read_file", child.LastTool);
        Assert.Equal("scripted", child.Model);
        Assert.Empty(child.Goal);
        Assert.True(child.CanSteer);
        Assert.Empty(api.Host.Workers(id));
        Assert.Empty(api.Host.WorkerOutcomes(id));
        Assert.False(api.Host.CancelWorker(id, child.SubagentId));
        Assert.Null(api.Registry.Get(child.ChildSessionId!));
        var tail = await viewer.ReadSubagentTailAsync(child, Token);
        Assert.True(tail.Available);
        Assert.Contains("Reading a file", tail.Text);
        Assert.DoesNotContain("notes.md", tail.Text);
        Assert.DoesNotContain("internal file contents", tail.Text);
        Assert.DoesNotContain("unpublished child draft", tail.Text);
        var open = await viewer.ReadSubagentTranscriptAsync(id, child.SubagentId, cancellationToken: Token);
        Assert.True(open.Available && open.Running && open.Reset);
        Assert.Empty(open.Messages);
        Assert.NotNull(open.NextCursor);
        release.SetResult();
        var completed = (await events.NextAsync("subagent.complete")).Subagent!;
        Assert.Equal(child.SubagentId, completed.SubagentId);
        Assert.Equal("completed", completed.Status);
        Assert.Equal("parent finished", (await events.NextAsync("message.complete")).Text);
        var done = await viewer.ListSubagentsAsync(id, Token);
        Assert.Empty(done.Subagents);
        var outcome = Assert.Single(done.Outcomes);
        Assert.Equal(child.DelegationId, outcome.DelegationId);
        Assert.Equal(child.SubagentId, outcome.SubagentId);
        Assert.Equal("completed", outcome.Status);
        var page = await viewer.ReadSubagentTranscriptAsync(id, child.SubagentId, open.NextCursor, 1, Token);
        Assert.False(page.Reset || page.Running);
        var message = Assert.Single(page.Messages);
        Assert.Equal("assistant", message.Role);
        Assert.Contains("Finding: one title", message.Content);
        Assert.DoesNotContain("Review the headings", message.Content);
        Assert.DoesNotContain("draft briefing", message.Content);
        Assert.DoesNotContain("/private/name", message.Content);
        var empty = await viewer.ReadSubagentTranscriptAsync(id, child.SubagentId, page.NextCursor, 1, Token);
        Assert.Empty(empty.Messages);
        Assert.False(empty.Reset);
        Assert.NotNull(empty.NextCursor);
        Assert.False((await viewer.ReadSubagentTailAsync(child, Token)).Available);
        var childCalls = api.Provider.Calls.Where(c => !Parent(c)).ToArray();
        Assert.Equal(2, childCalls.Length);
        Assert.Equal(["read_file", "search_files", "todo_list"], childCalls[0].Tools.Select(t => t.Name).Order());
        Assert.Contains("internal file contents", childCalls[1].Messages[^1].Content);
        Assert.DoesNotContain(api.Provider.Calls.SelectMany(c => c.Messages), row => row.Content.Contains("private-instructions"));
        Assert.DoesNotContain(events.All, e => e.Text?.Contains("unpublished child draft") == true);
    }

    [Fact]
    public async Task SteeringReceiptsSurvivePauseGenerationChangesAndRestartWithoutRequeuing()
    {
        await using var api = new LocalApi();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Provider.Script = async call =>
        {
            if (Parent(call)) return Reply(call);
            started.TrySetResult();
            await release.Task.WaitAsync(call.Token);
            return new("assistant", "Checked");
        };
        await api.StartAsync(enableWorkspace: true, allowDelegation: true);
        string id;
        const string guidance = "also count the subsections";
        const string key = "correction-1";
        object retry;
        string receipt;
        await using (var viewer = await api.ConnectAsync())
        {
            var events = new Events(viewer);
            id = (await viewer.CreateAsync(cancellationToken: Token)).Id;
            var prompt = await Request(viewer, events, id);
            await viewer.RespondAsync(prompt, "once", Token);
            await events.NextAsync("subagent.start");
            await started.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            var child = Assert.Single((await viewer.ListSubagentsAsync(id, Token)).Subagents);
            Assert.True((await viewer.SteerSubagentAsync(child, "check the level", Token)).Queued);
            object Input(string text, string request = key) => new
            {
                session_id = id, subagent_id = child.SubagentId, execution_generation = prompt.ExecutionGeneration,
                request_id = request, text
            };
            retry = Input(guidance);
            var first = await viewer.RequestAsync("subagent.steer", retry, Token);
            receipt = first.GetRawText();
            Assert.Equal("queued", first.GetProperty("status").GetString());
            await Refused("request_conflict", () => viewer.RequestAsync("subagent.steer", Input("different"), Token));
            await Refused("request_conflict", () => viewer.RequestAsync("session.mutate", new
            {
                session_id = id, request_id = key, operation = "rename", expected_revision = 0, payload = new { title = "new" }
            }, Token));
            api.Host.Pause.Engage("private reason");
            Assert.Equal(receipt, (await viewer.RequestAsync("subagent.steer", retry, Token)).GetRawText());
            await Refused("dispatch_paused", () => viewer.RequestAsync("subagent.steer", Input("new", "next"), Token));
            release.SetResult();
            await events.NextAsync("message.complete");
            Assert.True(api.Host.Pause.Resume());
            var childCalls = api.Provider.Calls.Where(c => !Parent(c)).ToArray();
            Assert.Equal(2, childCalls.Length);
            var inputs = string.Join('\n', childCalls[^1].Messages.Where(m => m.Role == "user").Select(m => m.Content));
            Assert.Equal(2, inputs.Split("check the level").Length);
            Assert.Equal(2, inputs.Split(guidance).Length);
            Assert.True(inputs.IndexOf("check the level", StringComparison.Ordinal) < inputs.IndexOf(guidance, StringComparison.Ordinal));
            var second = await Request(viewer, events, id, "again");
            await Refused("generation_conflict", () => viewer.RequestAsync("subagent.steer", Input("new", "next"), Token));
            Assert.Equal(receipt, (await viewer.RequestAsync("subagent.steer", retry, Token)).GetRawText());
            await viewer.RespondAsync(second, "deny", Token);
            await events.NextAsync("message.complete");
        }

        var calls = api.Provider.Calls.Count;
        await api.StartAsync(enableWorkspace: true, allowDelegation: true);
        await using var reconnected = await api.ConnectAsync();
        await Refused("not_attached", () => reconnected.RequestAsync("subagent.steer", retry, Token));
        await reconnected.ResumeAsync(id, Token);
        Assert.Equal(receipt, (await reconnected.RequestAsync("subagent.steer", retry, Token)).GetRawText());
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(api.Host.Profile.Home, "api-sessions.db"), Pooling = false
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT result FROM edits WHERE request_id=$request";
        command.Parameters.AddWithValue("$request", key);
        Assert.Equal("""{"status":"queued"}""", command.ExecuteScalar());
        // Simulate process loss after recording intent but before settling it.
        command.CommandText = "UPDATE edits SET result=NULL WHERE request_id=$request";
        Assert.Equal(1, command.ExecuteNonQuery());
        await Refused("outcome_unknown", () => reconnected.RequestAsync("subagent.steer", retry, Token));
        Assert.Equal(calls, api.Provider.Calls.Count);
    }

    [Fact]
    public async Task OnlyTheAttachedParentCanControlAnExactChildAndStopLeavesItsSiblingRunning()
    {
        await using var api = new LocalApi();
        const string input = """{"tasks":[{"goal":"Check spelling"},{"goal":"Check grammar"}]}""";
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Provider.Script = async call =>
        {
            if (Parent(call)) return Reply(call, input);
            await release.Task.WaitAsync(call.Token);
            return new("assistant", "Done");
        };
        var privateId = api.Host.CreateChat("private", api.Workspace).Id;
        await api.StartAsync(enableWorkspace: true, allowDelegation: true);
        await using var viewer = await api.ConnectAsync();
        await using var observer = await api.ConnectAsync();
        var events = new Events(viewer);
        var id = (await viewer.CreateAsync(cancellationToken: Token)).Id;
        var sibling = (await observer.CreateAsync(cancellationToken: Token)).Id;
        var prompt = await Request(viewer, events, id);
        await viewer.RespondAsync(prompt, "once", Token);
        await events.NextAsync("subagent.start");
        var roster = (await viewer.ListSubagentsAsync(id, Token)).Subagents.OrderBy(w => w.TaskIndex).ToArray();
        Assert.Equal(2, roster.Length);
        var target = roster[0].SubagentId;
        Assert.Equal(roster[1].DelegationId, roster[0].DelegationId);
        Assert.NotEqual(roster[1].SubagentId, target);
        await Refused("not_found", () => viewer.RequestAsync("subagent.list", new { session_id = privateId }, Token));
        await Refused("profile_mismatch", () => viewer.RequestAsync("subagent.list", new { session_id = id, profile = "unrelated" }, Token));
        await Refused("not_attached", () => observer.RequestAsync("subagent.interrupt", new { session_id = id, subagent_id = target }, Token));
        await Refused("not_attached", () => observer.RequestAsync("session.transcript", new { session_id = id, subagent_id = target }, Token));
        var other = new { session_id = sibling, subagent_id = target };
        Assert.False((await observer.RequestAsync("subagent.tail", other, Token)).GetProperty("available").GetBoolean());
        Assert.False((await observer.RequestAsync("subagent.interrupt", other, Token)).GetProperty("found").GetBoolean());
        Assert.False((await observer.ReadSubagentTranscriptAsync(sibling, target, cancellationToken: Token)).Available);
        var next = (await viewer.RequestAsync("session.transcript", new { session_id = id, subagent_id = target }, Token))
            .GetProperty("next_cursor").GetString();
        await Refused("invalid_params", () => viewer.RequestAsync("session.transcript",
            new { session_id = id, subagent_id = roster[1].SubagentId, cursor = next }, Token));
        await Refused("generation_conflict", () => viewer.RequestAsync("subagent.interrupt",
            new { session_id = id, subagent_id = target, execution_generation = 0 }, Token));
        await Refused("invalid_params", () => viewer.RequestAsync("subagent.steer",
            new { session_id = id, subagent_id = target, text = new string('漢', 3000) }, Token));
        await Refused("invalid_params", () => viewer.RequestAsync("subagent.steer",
            new { session_id = id, subagent_id = target, text = "hidden\0text" }, Token));
        await Refused("invalid_params", () => viewer.RequestAsync("subagent.steer",
            new { session_id = id, subagent_id = target, text = "more", cwd = api.Workspace }, Token));
        await Refused("not_found", () => observer.ResumeAsync(roster[0].ChildSessionId!, Token));
        await observer.ResumeAsync(id, Token);
        var fromObserver = (await observer.ListSubagentsAsync(id, Token)).Subagents.Single(w => w.SubagentId == target);
        api.Host.Pause.Engage("private reason");
        Assert.True((await observer.InterruptSubagentAsync(fromObserver, Token)).Found);
        var stopped = (await events.NextAsync("subagent.complete")).Subagent!;
        Assert.Equal(target, stopped.SubagentId);
        Assert.Equal("interrupted", stopped.Status);
        var remaining = await viewer.ListSubagentsAsync(id, Token);
        Assert.Equal(roster[1].SubagentId, Assert.Single(remaining.Subagents).SubagentId);
        Assert.Equal("interrupted", Assert.Single(remaining.Outcomes).Status);
        var ended = await viewer.ReadSubagentTranscriptAsync(id, target, cancellationToken: Token);
        Assert.True(ended.Available);
        Assert.False(ended.Running);
        Assert.Empty(ended.Messages);
        release.SetResult();
        Assert.Equal("parent finished", (await events.NextAsync("message.complete")).Text);
        var finished = await viewer.ListSubagentsAsync(id, Token);
        Assert.Equal(["interrupted", "completed"], finished.Outcomes.Select(item => item.Status));
        Assert.Empty(finished.Subagents);
    }

    [Fact]
    public async Task ReportSurvivesOnlyUnderTheSameOptedInParentAndDisappearsAfterRewind()
    {
        await using var api = new LocalApi();
        api.Provider.Script = call => Task.FromResult(Parent(call) ? Reply(call) : new ChatMessage("assistant", "Saved finding"));
        await api.StartAsync(enableWorkspace: true, allowDelegation: true);
        string id, worker;
        await using (var viewer = await api.ConnectAsync())
        {
            var events = new Events(viewer);
            id = (await viewer.CreateAsync(cancellationToken: Token)).Id;
            var approval = await Request(viewer, events, id);
            await viewer.RespondAsync(approval, "once", Token);
            await events.NextAsync("message.complete");
            var done = Assert.Single((await viewer.ListSubagentsAsync(id, Token)).Outcomes);
            worker = done.SubagentId!;
            var branch = api.Registry.Branch(id);
            await viewer.ResumeAsync(branch.Id, Token);
            Assert.Empty((await viewer.ListSubagentsAsync(branch.Id, Token)).Outcomes);
            Assert.False((await viewer.ReadSubagentTranscriptAsync(branch.Id, worker, cancellationToken: Token)).Available);
            Assert.Single(events.All, e => e.Type == "subagent.start");
            Assert.Single(events.All, e => e.Type == "subagent.complete");
        }
        await api.StartAsync(enableWorkspace: true);
        await using (var disabled = await api.ConnectAsync())
        {
            await disabled.ResumeAsync(id, Token);
            await Refused("unknown_method", () => disabled.ListSubagentsAsync(id, Token));
            await Refused("invalid_params", () => disabled.ReadSubagentTranscriptAsync(id, worker, cancellationToken: Token));
        }
        await api.StartAsync(enableWorkspace: true, allowDelegation: true);
        await using var owner = await api.ConnectAsync();
        await owner.ResumeAsync(id, Token);
        Assert.Equal(worker, Assert.Single((await owner.ListSubagentsAsync(id, Token)).Outcomes).SubagentId);
        var saved = await owner.ReadSubagentTranscriptAsync(id, worker, cancellationToken: Token);
        Assert.Equal("Saved finding", Assert.Single(saved.Messages).Content);
        Assert.False(saved.Running);
        var cut = await owner.PrepareRewindAsync(id, cancellationToken: Token);
        Assert.NotNull(cut);
        await owner.RewindAsync(cut, Token);
        Assert.Empty((await owner.ListSubagentsAsync(id, Token)).Outcomes);
        var missing = await owner.ReadSubagentTranscriptAsync(id, worker, cancellationToken: Token);
        Assert.False(missing.Available);
        Assert.Null(missing.NextCursor);
        Assert.Null(missing.ChildSessionId);
        Assert.Empty(missing.Messages);
        Assert.Equal(3, api.Provider.Calls.Count);
    }

    [Fact]
    public async Task ReconnectRequiresFreshControlsAndWorkerFailureDoesNotPublishPrivateDiagnostics()
    {
        await using var api = new LocalApi();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Provider.Script = async call =>
        {
            if (Parent(call)) return Reply(call);
            call.Delta("partial reasoning");
            await release.Task.WaitAsync(call.Token);
            throw new InvalidOperationException("private diagnostic");
        };
        await api.StartAsync(enableWorkspace: true, allowDelegation: true);
        await using var viewer = await api.ConnectAsync();
        var events = new Events(viewer);
        var id = (await viewer.CreateAsync(cancellationToken: Token)).Id;
        var prompt = await Request(viewer, events, id);
        await viewer.RespondAsync(prompt, "once", Token);
        await events.NextAsync("subagent.start");
        var old = Assert.Single((await viewer.ListSubagentsAsync(id, Token)).Subagents);
        await viewer.ReconnectAsync(Token);
        await events.NextAsync("session.snapshot");
        await Assert.ThrowsAsync<InvalidOperationException>(() => viewer.InterruptSubagentAsync(old, Token));
        var current = Assert.Single((await viewer.ListSubagentsAsync(id, Token)).Subagents);
        Assert.Equal(old.SubagentId, current.SubagentId);
        Assert.Equal(old.StartedAt, current.StartedAt);
        Assert.True((await viewer.ReadSubagentTailAsync(current, Token)).Available);
        release.SetResult();
        Assert.Equal("parent finished", (await events.NextAsync("message.complete")).Text);
        var failed = Assert.Single((await viewer.ListSubagentsAsync(id, Token)).Outcomes);
        Assert.Equal("failed", failed.Status);
        var page = await viewer.ReadSubagentTranscriptAsync(id, current.SubagentId, cancellationToken: Token);
        Assert.Empty(page.Messages);
        var replay = await viewer.RequestAsync("session.events.since", new { session_id = id, last_sequence = 0 }, Token);
        Assert.DoesNotContain("private diagnostic", replay.GetRawText());
        Assert.DoesNotContain("partial reasoning", replay.GetRawText());
        Assert.Equal(3, api.Provider.Calls.Count);
    }
}
