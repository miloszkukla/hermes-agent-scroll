using System.Collections.Concurrent;
using System.Text.Json;
using Hermes.Core;
using Hermes.Runtime;
using Hermes.Storage;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Fact]
    public async Task DelegationSharedWorkspaceRequiresExactOwnerAndNeverUsesPrivateRoute()
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(15));
        var token = lifetime.Token;
        const string key = "temporary-owner-secret+<value>";
        var route = new SubagentRoute(ProviderKind.Responses, "http://localhost:9999/private", "private-model", "");
        _host.Configure(_host.Settings with { Subagents = route }, key);
        var chat = _host.Store.Create(workspace: _workspace, apiManaged: true);
        var scope = new object();
        var entered = Signal();
        var release = Signal();
        var terminal = Signal();
        var approved = new ConcurrentQueue<ApprovalRequest>();
        var events = new ConcurrentQueue<DelegatedWorker>();
        _provider.Respond = async (rows, ct) =>
        {
            if (rows[^1].Content == "Parent")
                return Delegate(JsonSerializer.Serialize(new { goal = "Review approved files", context = "Read " + key }));
            if (rows[^1].Content.StartsWith("Review approved files", StringComparison.Ordinal))
            {
                entered.SetResult();
                await release.Task.WaitAsync(ct);
                return new("assistant", "Preliminary answer");
            }
            return new("assistant", rows[^1].Role == "tool" ? "Parent finished" : "Reviewed " + key);
        };
        var callbacks = new TurnCallbacks(Approve: (request, _) =>
        {
            approved.Enqueue(request);
            return Task.FromResult(true);
        })
        {
            AllowDelegation = true,
            WorkerScope = scope,
            WorkerChanged = update =>
            {
                events.Enqueue(update);
                if (update.FinishedAt != null) terminal.TrySetResult();
            }
        };
        var turn = _host.SendAsync(chat.Id, "Parent", callbacks, cancellationToken: token,
            workspaceOnly: true, modelOverride: "selected-model", expectedWorkspace: _workspace);
        await entered.Task.WaitAsync(token);
        var active = Assert.Single(_host.Workers(chat.Id, scope));
        Assert.Empty(_host.Workers(chat.Id));
        Assert.Empty(_host.Workers(chat.Id, new object()));
        Assert.False(_host.CancelWorker(chat.Id, active.Id));
        Assert.False(_host.CancelWorker(chat.Id, active.Id, new object()));
        Assert.False(_host.TrySteerWorker(chat.Id, active.Id, "Private message", out _, new object()));
        Assert.True(_host.TrySteerWorker(chat.Id, active.Id, "Clarify " + key, out var delivered, scope));
        release.SetResult();
        Assert.True(await delivered.WaitAsync(token));
        Assert.Equal("Parent finished", (await turn).Content);
        await terminal.Task.WaitAsync(token);
        var approval = Assert.Single(approved);
        Assert.Contains("selected-model", approval.Details);
        Assert.Contains("Additional provider charges", approval.Details);
        Assert.Contains(_workspace, approval.Details);
        Assert.DoesNotContain("private", approval.Details);
        Assert.DoesNotContain("temporary-owner", approval.Details);
        Assert.Equal("selected-model", Assert.Single(_routes).Model);
        var child = _provider.Requests.Where(request => request.Messages[1].Content.StartsWith("Review approved", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, child.Length);
        Assert.Equal("Clarify ***", child[^1].Messages[^1].Content);
        Assert.All(child, request => Assert.DoesNotContain(key, string.Join('\n', request.Messages.Select(row => row.Content))));
        Assert.Equal("Reviewed ***", Assert.Single(WorkerReceipt(chat.Id)).GetProperty("summary").GetString());
        Assert.Empty(_host.WorkerOutcomes(chat.Id));
        Assert.Null(_host.WorkerOutcome(chat.Id, active.Id));
        Assert.All(events, update =>
        {
            Assert.Equal(active.Id, update.Id);
            Assert.Equal("", update.Goal);
            Assert.Equal("selected-model", update.Model);
            var view = JsonSerializer.Serialize(update);
            Assert.DoesNotContain("Review approved files", view);
            Assert.DoesNotContain("temporary-owner", view);
            Assert.DoesNotContain("Preliminary", view);
            Assert.DoesNotContain("Clarify", view);
        });
        Assert.Equal(WorkerState.Completed, events.Last().State);
    }

    [Theory]
    [InlineData("no-scope")]
    [InlineData("no-opt-in")]
    [InlineData("private")]
    [InlineData("no-files")]
    [InlineData("disabled")]
    [InlineData("no-folder")]
    [InlineData("read-only")]
    [InlineData("no-approval")]
    [InlineData("zero-limit")]
    public async Task DelegationSharedWorkspaceDefaultAndEveryMissingPermissionAreDenied(string missing)
    {
        var disabled = missing switch
        {
            "no-files" => Toolset.Files,
            "disabled" => Toolset.Delegation,
            _ => Toolset.None
        };
        _host.Configure(_host.Settings with { DisabledToolsets = disabled, SubagentLimit = missing == "zero-limit" ? 0 : 1 });
        var workspace = missing == "no-folder" ? null : _workspace;
        var chat = _host.Store.Create(workspace: workspace, apiManaged: missing != "private");
        var callbacks = new TurnCallbacks(Approve: missing == "no-approval" ? null : Allow)
        {
            AllowDelegation = missing != "no-opt-in",
            WorkerScope = missing == "no-scope" ? null : new object()
        };
        await _host.SendAsync(chat.Id, "Parent", callbacks, cancellationToken: Token, workspaceOnly: true,
            accessOverride: missing == "read-only" ? AccessMode.ReadOnly : AccessMode.Ask, expectedWorkspace: workspace);
        Assert.DoesNotContain("delegate_task", Assert.Single(_provider.Requests).Tools);
    }

    [Fact]
    public async Task DelegationEveryJoinedObjectFitsAfterEscapingUnicodeAndRedactingKnownKeys()
    {
        const string key = "secret+\"<&'tail";
        _host.Configure(_host.Settings with { SubagentLimit = 8 }, key);
        var chat = _host.CreateChat();
        var args = JsonSerializer.Serialize(new
        {
            tasks = Enumerable.Range(1, 8).Select(number => new { goal = number + new string('界', 126) + "🔎" })
        });
        var payload = key + string.Concat(Enumerable.Repeat("🔎'&\"<\n", 2800));
        _provider.Respond = (rows, _) => Task.FromResult(rows[^1].Content == "Parent"
            ? Delegate(args) : new ChatMessage("assistant", rows[^1].Role == "tool" ? "Finished" : payload));
        await _host.SendAsync(chat.Id, "Parent", new(Approve: Allow), cancellationToken: Token);
        var results = WorkerReceipt(chat.Id);
        Assert.Equal(8, results.Length);
        for (int i = 0; i < results.Length; i++)
        {
            var result = results[i];
            Assert.Equal("completed", result.GetProperty("status").GetString());
            var summary = result.GetProperty("summary").GetString()!;
            var goal = result.GetProperty("goal").GetString()!;
            Assert.StartsWith("***", summary);
            Assert.StartsWith((i + 1).ToString(), goal);
            Assert.EndsWith("[truncated]", summary);
            Assert.DoesNotContain('\uFFFD', summary + goal);
        }
        Assert.Equal(8, _host.WorkerOutcomes(chat.Id).Count);
        Assert.All(_host.WorkerOutcomes(chat.Id), item => Assert.DoesNotContain(key, item.Summary));
    }

    [Fact]
    public async Task DelegationPinsChildCredentialBeforeApprovalAndMasksTheJsonForm()
    {
        const string key = "temporary-child+\"sensitive<>";
        var variable = "TEST_CHILD_KEY_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, key);
        try
        {
            var route = new SubagentRoute(ProviderKind.Responses, "http://localhost:9999/v1", "reader", variable);
            _host.Configure(_host.Settings with { Subagents = route }, "parent-key");
            var chat = _host.CreateChat();
            _provider.Respond = (rows, _) => Task.FromResult(rows[^1].Content switch
            {
                "Parent" => Delegate("""{"goal":"Inspect"}"""),
                _ when rows[^1].Role == "tool" => new ChatMessage("assistant", "Done"),
                _ => new ChatMessage("assistant", JsonSerializer.Serialize(new { observation = key }))
            });
            await _host.SendAsync(chat.Id, "Parent", new(Approve: (_, _) =>
            {
                Environment.SetEnvironmentVariable(variable, "other-child-key");
                return Task.FromResult(true);
            }), cancellationToken: Token);

            Assert.Equal(["parent-key", key], _routes.Select(route => route.ApiKey));
            var summary = Assert.Single(WorkerReceipt(chat.Id)).GetProperty("summary").GetString()!;
            Assert.Equal("***", JsonElement.Parse(summary).GetProperty("observation").GetString());
            Assert.DoesNotContain("sensitive", Assert.Single(_host.WorkerOutcomes(chat.Id)).Summary);
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
    }

    private sealed class MeteredWorkerProvider : IChatProvider
    {
        public Task<ChatMessage> CompleteAsync(IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools, Action<string> onText, Action<TokenUsage>? onUsage = null,
            CancellationToken cancellationToken = default)
        {
            var text = messages[^1].Content.Trim();
            if (text == "Begin" || messages[^1].Role == "tool")
            {
                onUsage?.Invoke(new(1, 2));
                return Task.FromResult(text == "Begin"
                    ? Delegate("""{"tasks":[{"goal":"Partial"},{"goal":"Error"}]}""")
                    : new ChatMessage("assistant", "Done"));
            }
            onUsage?.Invoke(new(17, 9, 7));
            onText("Private unfinished child text.");
            if (text == "Partial") throw new InvalidDataException("Raw provider exception.");
            return Task.FromResult(new ChatMessage("assistant", "Private provider error.", IsError: true));
        }
    }

    [Fact]
    public async Task DelegationPartialUsageSurvivesStreamAndProviderFailureWithoutSavingTheirText()
    {
        using var host = new AgentHost(new Profile(_root.FullName, "metered"), _ => new MeteredWorkerProvider());
        var route = new SubagentRoute(ProviderKind.Responses, "http://localhost:9999/v1", "reader", "");
        host.Configure(new Preferences { Model = "parent", Subagents = route });
        var chat = host.CreateChat();
        var usage = new ConcurrentQueue<TokenUsage>();
        await host.SendAsync(chat.Id, "Begin", new(Approve: Allow, Usage: usage.Enqueue), cancellationToken: Token);
        Assert.Equal(4, usage.Count);
        var report = host.Store.Usage();
        Assert.Equal(new TokenUsage(36, 22, 14), report.Totals);
        Assert.Equal(new ModelUsage("reader", new(34, 18, 14), 2), Assert.Single(report.Models, m => m.Model == "reader"));
        Assert.Equal(new ModelUsage("parent", new(2, 4), 2), Assert.Single(report.Models, m => m.Model == "parent"));
        var workers = host.Workers(chat.Id);
        Assert.Equal(2, workers.Count);
        Assert.All(workers, worker =>
        {
            Assert.Equal(WorkerState.Failed, worker.State);
            Assert.Equal(new TokenUsage(17, 9, 7), worker.Usage);
        });
        Assert.All(host.WorkerOutcomes(chat.Id), outcome => Assert.Null(outcome.Summary));
        var receipt = host.Store.Messages(chat.Id)[^2].Content;
        Assert.DoesNotContain("Private", receipt);
        Assert.DoesNotContain("Raw provider", receipt);
    }

    [Fact]
    public async Task DelegationActivityRetainsFixedLabelsAndExactToolCountWithoutBlockingTheTurn()
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(15));
        var token = lifetime.Token;
        var chat = _host.CreateChat(workspace: _workspace);
        var observing = Signal();
        using var gate = new ManualResetEventSlim();
        _host.WorkersChanged += _ =>
        {
            observing.TrySetResult();
            gate.Wait(token);
        };
        _provider.Respond = async (rows, ct) =>
        {
            if (rows[^1].Content == "Parent") return Delegate("""{"goal":"Inspect the project"}""");
            if (rows[^1].Role == "tool") return new ChatMessage("assistant", "Done");
            await observing.Task.WaitAsync(ct);
            return new("assistant", "", Enumerable.Range(1, 40).Select(i =>
                new ToolCall("read-" + i, "read_file", JsonSerializer.Serialize(new { path = $"private-file-{i}.md" }))).ToArray());
        };
        try
        {
            await _host.SendAsync(chat.Id, "Parent", new(Approve: Allow), cancellationToken: token);
            var worker = Assert.Single(_host.Workers(chat.Id));
            Assert.Equal(WorkerState.Completed, worker.State);
            Assert.Equal(40, worker.ToolCount);
            Assert.Equal(32, worker.Activity.Count);
            Assert.All(worker.Activity.Take(31), row => Assert.Equal("Reading a file", row.Text));
            Assert.Equal("Completed", worker.Activity[^1].Text);
        }
        finally { gate.Set(); }
    }

    [Fact]
    public async Task DelegationMissingChildCredentialSettlesAllTasksWithoutSendingParentKey()
    {
        var variable = "UNSET_" + Guid.NewGuid().ToString("N");
        var route = new SubagentRoute(ProviderKind.Responses, "http://localhost:9999/v1", "reader", variable);
        _host.Configure(_host.Settings with { Subagents = route }, "private-key");
        var chat = _host.CreateChat();
        RequestTool("delegate_task", """{"tasks":[{"goal":"Inspect"},{"goal":"Review"}]}""");
        await _host.SendAsync(chat.Id, "Begin", new(Approve: Allow), cancellationToken: Token);
        var results = WorkerReceipt(chat.Id);
        Assert.Equal(2, results.Length);
        Assert.All(results, result =>
        {
            Assert.Equal("failed", result.GetProperty("status").GetString());
            Assert.DoesNotContain(variable, result.GetRawText());
            Assert.DoesNotContain("private-key", result.GetRawText());
        });
        Assert.All(_host.WorkerOutcomes(chat.Id), worker => Assert.Equal(WorkerStatus.Failed, worker.Status));
        Assert.Single(_routes);
        Assert.Equal(2, _host.Store.Usage().Requests);
    }
}
