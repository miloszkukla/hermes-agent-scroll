using System.Collections.Concurrent;
using System.Text.Json;
using Hermes.Core;
using Hermes.Runtime;
using Hermes.Storage;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private static ChatMessage Delegate(string json) =>
        new("assistant", "", [new ToolCall("delegated", "delegate_task", json)]);

    private JsonElement[] WorkerReceipt(string sessionId)
    {
        var tool = Assert.Single(_host.Store.Messages(sessionId), row => row.ToolName == "delegate_task");
        Assert.False(tool.IsError);
        Assert.InRange(tool.Content.Length, 2, 24000);
        return JsonElement.Parse(tool.Content).EnumerateArray().ToArray();
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task DelegationSteersAndStopsExactLiveWorkersWhileAccountingEveryGenerationOnce()
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(15));
        var token = lifetime.Token;
        var chat = _host.CreateChat(workspace: _workspace);
        var other = _host.CreateChat();
        var entered = Signal();
        var release = Signal();
        var observed = Signal();
        var usage = new ConcurrentQueue<TokenUsage>();
        _host.WorkersChanged += _ => throw new InvalidOperationException("Broken observer");
        _host.WorkersChanged += id =>
        {
            if (id == chat.Id && _host.Workers(id).Count == 2) observed.TrySetResult();
        };
        _provider.Respond = async (rows, ct) =>
        {
            if (rows[^1].Role == "tool") return new("assistant", "Parent finished");
            switch (rows[^1].Content.Trim())
            {
                case "Begin":
                    return Delegate("""{"tasks":[{"goal":"Inspect alpha"},{"goal":"Inspect beta"}]}""");
                case "Inspect alpha":
                    await release.Task.WaitAsync(ct);
                    return new("assistant", "Initial answer");
                case "Inspect beta":
                    entered.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                    break;
                case "Check the deadline":
                    return new("assistant", "Check the deadline. The reviewer found a conflict.");
            }
            throw new InvalidOperationException();
        };
        var turn = _host.SendAsync(chat.Id, "Begin", new(Approve: Allow, Usage: usage.Enqueue), cancellationToken: token);
        await Task.WhenAll(entered.Task, observed.Task).WaitAsync(token);
        var workers = _host.Workers(chat.Id);
        Assert.Equal([1, 2], workers.Select(worker => worker.Index));
        Assert.Equal(workers[0].BatchId, workers[1].BatchId);
        Assert.All(workers, worker => Assert.Equal(WorkerState.Running, worker.State));
        var first = workers[0].Id;
        var second = workers[1].Id;
        Assert.False(_host.CancelWorker(other.Id, first));
        Assert.False(_host.CancelWorker(chat.Id, first[..12]));
        Assert.False(_host.TrySteerWorker(chat.Id, first, "   ", out _));
        Assert.False(_host.TrySteerWorker(chat.Id, first, new string('界', 2731), out _));
        Assert.False(_host.TrySteerWorker(chat.Id, first, new string('x', 4001), out _));
        Assert.False(_host.TrySteerWorker(chat.Id, second, "\u001b[0m", out _));
        Assert.False(_host.TrySteerWorker(other.Id, first, "Wrong parent", out _));
        Assert.True(_host.TrySteerWorker(chat.Id, first, "Check the deadline", out var delivered));
        Assert.True(_host.TrySteerWorker(chat.Id, second, "Discard this request", out var discarded));
        Assert.False(delivered.IsCompleted);
        _host.Pause.Engage("Private pause reason");
        Assert.False(_host.TrySteerWorker(chat.Id, first, "Paused", out _));
        Assert.True(_host.CancelWorker(chat.Id, second));
        Assert.False(_host.CancelWorker(chat.Id, second));
        Assert.False(await discarded.WaitAsync(token));
        release.SetResult();
        Assert.True(await delivered.WaitAsync(token));
        Assert.Equal("Parent finished", (await turn).Content);
        Assert.False(_host.CancelWorker(chat.Id, first));
        Assert.False(_host.TrySteerWorker(chat.Id, first, "Too late", out _));

        var finished = _host.Workers(chat.Id);
        Assert.Equal([WorkerState.Completed, WorkerState.Cancelled], finished.Select(worker => worker.State));
        Assert.All(finished, worker =>
        {
            Assert.NotNull(worker.FinishedAt);
            Assert.False(worker.CanSteer);
            Assert.DoesNotContain("Check the deadline", JsonSerializer.Serialize(worker));
        });
        Assert.Equal(new TokenUsage(30, 10), finished[0].Usage);
        Assert.Equal(new TokenUsage(0, 0), finished[1].Usage);
        Assert.Equal(4, usage.Count);
        Assert.Equal(4, _host.Store.Usage().Requests);
        Assert.Equal(60, _host.Store.Get(chat.Id)!.InputTokens);
        var report = _host.WorkerOutcome(chat.Id, first)!;
        Assert.Equal(WorkerStatus.Completed, report.Status);
        Assert.Contains("conflict", report.Summary);
        Assert.DoesNotContain("Check the deadline", report.Summary);
        Assert.Null(_host.WorkerOutcome(other.Id, first));
        Assert.Equal(WorkerStatus.Cancelled, _host.WorkerOutcome(chat.Id, second)!.Status);
        Assert.Null(_host.WorkerOutcome(chat.Id, second)!.Summary);
        var results = WorkerReceipt(chat.Id);
        Assert.Equal([first, second], results.Select(result => result.GetProperty("worker_id").GetString()));
        Assert.Equal(["completed", "cancelled"], results.Select(result => result.GetProperty("status").GetString()));
        Assert.DoesNotContain("Discard this request", JsonSerializer.Serialize(results));
        Assert.DoesNotContain("Private pause reason", JsonSerializer.Serialize(results));
        Assert.DoesNotContain(_host.Store.Messages(chat.Id), row => row.Role == "user" && row.Content != "Begin");
    }

    [Fact]
    public async Task DelegationParentCancellationKeepsFinishedAndFailedSiblingsAndAToolReceipt()
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(15));
        var pending = Signal();
        var chat = _host.CreateChat();
        _provider.Respond = async (rows, ct) =>
        {
            switch (rows[^1].Content.Trim())
            {
                case "Begin": return Delegate("""{"tasks":[{"goal":"Completed"},{"goal":"Timeout"},{"goal":"Pending"}]}""");
                case "Completed": return new("assistant", "Independent report");
                case "Timeout": throw new OperationCanceledException("Untrusted upstream detail");
                case "Pending":
                    pending.SetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                    break;
            }
            throw new InvalidOperationException();
        };
        var turn = _host.SendAsync(chat.Id, "Begin", new(Approve: Allow), cancellationToken: lifetime.Token);
        await pending.Task.WaitAsync(lifetime.Token);
        await lifetime.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn);
        var rows = _host.WorkerOutcomes(chat.Id);
        Assert.Equal([WorkerStatus.Completed, WorkerStatus.Failed, WorkerStatus.Cancelled], rows.Select(row => row.Status));
        Assert.Equal("Independent report", rows[0].Summary);
        Assert.All(rows.Skip(1), row => Assert.Null(row.Summary));
        var results = WorkerReceipt(chat.Id);
        Assert.Equal(["completed", "failed", "cancelled"], results.Select(result => result.GetProperty("status").GetString()));
        Assert.DoesNotContain("Untrusted upstream", JsonSerializer.Serialize(results));
        Assert.Equal("delegated", _host.Store.Messages(chat.Id)[^1].ToolCallId);
    }

    [Fact]
    public async Task DelegationForcedWrapUpIsIncompleteAndLegitimateNoToolsIsComplete()
    {
        _host.Configure(_host.Settings with { SubagentIterations = 1 });
        var chat = _host.CreateChat(workspace: _workspace);
        File.WriteAllText(Path.Combine(_workspace, "private-file.md"), "Source material");
        _provider.Respond = (rows, _) => Task.FromResult(rows[^1].Content.Trim() switch
        {
            "Begin" => Delegate("""{"tasks":[{"goal":"Inspect","tools":["read_file"]},{"goal":"Summarize","tools":[]}]}"""),
            "Inspect" => new ChatMessage("assistant", "",
                [new ToolCall("read", "read_file", """{"path":"private-file.md"}""")]),
            "Summarize" => new ChatMessage("assistant", "Complete answer"),
            _ => new ChatMessage("assistant", "Progress")
        });
        await _host.SendAsync(chat.Id, "Begin", new(Approve: Allow), cancellationToken: Token);
        var workers = _host.Workers(chat.Id);
        Assert.Equal([WorkerState.Incomplete, WorkerState.Completed], workers.Select(worker => worker.State));
        Assert.Equal("read_file", workers[0].LastTool);
        Assert.Equal(1, workers[0].ToolCount);
        Assert.Equal(0, workers[1].ToolCount);
        Assert.Null(workers[1].LastTool);
        Assert.DoesNotContain("private-file", JsonSerializer.Serialize(workers));
        Assert.DoesNotContain("Source material", JsonSerializer.Serialize(workers));
        Assert.DoesNotContain("Progress", JsonSerializer.Serialize(workers));
        Assert.Equal(WorkerStatus.Incomplete, _host.WorkerOutcome(chat.Id, workers[0].Id)!.Status);
        Assert.Null(_host.WorkerOutcome(chat.Id, workers[0].Id)!.Summary);
        Assert.Equal("Complete answer", _host.WorkerOutcome(chat.Id, workers[1].Id)!.Summary);
        Assert.Equal(["incomplete", "completed"], WorkerReceipt(chat.Id).Select(x => x.GetProperty("status").GetString()));
        var inspect = Assert.Single(_provider.Requests, r => r.Messages[^1].Content.Trim() == "Inspect");
        Assert.Equal(["read_file"], inspect.Tools);
        Assert.Empty(Assert.Single(_provider.Requests, r => r.Messages[^1].Content.Trim() == "Summarize").Tools);
    }

    [Fact]
    public async Task DelegationRefusalCreatesNeitherWorkerRowsNorChildProviders()
    {
        var route = new SubagentRoute(ProviderKind.Responses, "http://localhost:9999/v1", "reader", "");
        _host.Configure(_host.Settings with { Subagents = route });
        var chat = _host.CreateChat(workspace: _workspace);
        var approvals = 0;
        RequestTool("delegate_task", """{"tasks":[{"goal":"Inspect"},{"goal":"Review"}]}""");
        await _host.SendAsync(chat.Id, "Begin", new(Approve: (_, _) =>
        {
            approvals++;
            return Task.FromResult(false);
        }), cancellationToken: Token);
        Assert.Equal(1, approvals);
        Assert.Single(_routes);
        Assert.Empty(_host.Workers(chat.Id));
        Assert.Empty(_host.WorkerOutcomes(chat.Id));
        Assert.Equal(2, _provider.Requests.Count);
        var result = _host.Store.Messages(chat.Id)[^2];
        Assert.True(result.IsError);
        Assert.Contains("declined", result.Content);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DelegationPauseBeforeOrDuringApprovalNeverDispatches(bool before)
    {
        var chat = _host.CreateChat();
        var approvals = 0;
        _provider.Respond = (rows, _) =>
        {
            if (rows[^1].Role == "tool") return Task.FromResult(new ChatMessage("assistant", "Done"));
            if (before) _host.Pause.Engage("Confidential operator reason");
            return Task.FromResult(Delegate("""{"goal":"Inspect this report"}"""));
        };
        await _host.SendAsync(chat.Id, "Begin", new(Approve: (_, _) =>
        {
            approvals++;
            _host.Pause.Engage("Confidential operator reason");
            return Task.FromResult(true);
        }), cancellationToken: Token);
        Assert.Equal(before ? 0 : 1, approvals);
        Assert.Empty(_host.WorkerOutcomes(chat.Id));
        Assert.Equal(2, _provider.Requests.Count);
        var tool = _host.Store.Messages(chat.Id)[^2];
        Assert.True(tool.IsError);
        Assert.Contains("paused", tool.Content);
        Assert.DoesNotContain("Confidential", tool.Content);
    }
}
