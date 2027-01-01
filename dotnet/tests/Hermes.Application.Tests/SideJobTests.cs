using System.Text;
using System.Text.Json;
using Hermes.Core;
using Hermes.Runtime;
using Hermes.Storage;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Fact]
    public async Task SideJobBackgroundApprovesOneDestinationAndNoParentContext()
    {
        const string key = "test+\"credential<&value>";
        _host.Configure(_host.Settings with
        {
            Fallbacks = new(Spare()), Instructions = "private instruction", OutputTokens = 700
        }, key);
        var chat = _host.CreateChat(workspace: _workspace, model: "parent-model");
        _host.Store.Append(chat.Id, new("user", "private parent question"));
        var held = _host.Store.EnqueueInput(chat.Id, "private queued input", []);
        _host.Store.SaveDraft(chat.Id, "private draft");
        _profile.SaveIdentity("private identity", null);
        File.WriteAllText(Path.Join(_workspace, "notes"), "A useful detail\n" + key);
        var before = _host.Store.Get(chat.Id);
        var prompt = "Check the notes " + key;
        var approvals = 0;
        _provider.Respond = (rows, _) => Task.FromResult(rows[^1].Role == "tool"
            ? new ChatMessage("assistant", "Safe finding " + key, Reasoning: "private reasoning")
            : new("assistant", "private partial", [new("inspect", "read_file", """{"path":"notes"}""")]));
        var handle = await _host.StartSideJobAsync(chat.Id, SideJobKind.Background, prompt, (request, _) =>
        {
            approvals++;
            Assert.Equal("background", request.ToolName);
            Assert.Contains("operator-model", request.Details);
            Assert.Contains(_workspace, request.Details);
            Assert.Contains("Provider charges", request.Details);
            Assert.Contains("Check the notes ***", request.Details);
            Assert.DoesNotContain(key, request.Details);
            Assert.Empty(_routes);
            Assert.Empty(_host.Store.SideJobs(chat.Id));
            _host.ConfigureTemporary(_host.Settings with { BaseUrl = "https://another.invalid/v1" }, "replacement");
            return Task.FromResult(true);
        }, Token, "operator-model");
        Assert.NotNull(handle);
        var receipt = await handle.Completion.WaitAsync(Token);
        Assert.Equal(1, approvals);
        Assert.Equal(SideJobStatus.Completed, receipt.Status);
        Assert.Equal("Safe finding ***", receipt.Summary);
        Assert.Equal(handle.Id, receipt.Id);
        Assert.Equal(receipt, _host.Store.SideJob(chat.Id, handle.Id));
        Assert.Equal(new TokenUsage(30, 10), receipt.Usage);
        Assert.Equal(2, receipt.Requests);
        var selected = Assert.Single(_routes);
        Assert.Equal("operator-model", selected.Model);
        Assert.Equal(key, selected.ApiKey);
        Assert.Equal(700, selected.MaxOutputTokens);
        Assert.False(selected.AllowRequestRetries);
        Assert.DoesNotContain("another.invalid", selected.BaseUrl);
        Assert.Equal(2, _provider.Requests.Count);
        var first = _provider.Requests.First();
        Assert.Equal(["system", "user"], first.Messages.Select(m => m.Role));
        Assert.Equal("Check the notes ***", first.Messages[^1].Content);
        Assert.DoesNotContain("private", first.Messages[^1].Content);
        Assert.All(_provider.Requests, request => Assert.Equal(["read_file", "search_files"], request.Tools));
        var read = _provider.Requests.Last().Messages[^1];
        Assert.Equal("tool", read.Role);
        Assert.Contains("A useful detail", read.Content);
        Assert.DoesNotContain(key, read.Content);
        Assert.DoesNotContain(JsonSerializer.Serialize(key)[1..^1], read.Content);
        Assert.Equal(before! with { InputTokens = 30, OutputTokens = 10 }, _host.Store.Get(chat.Id));
        Assert.Equal(held.Id, Assert.Single(_host.Store.QueuedInputs(chat.Id)).Id);
        Assert.Single(_host.Store.Messages(chat.Id));
        Assert.DoesNotContain("Safe finding", _host.Store.ExportJson(chat.Id));
        Assert.DoesNotContain("Safe finding", receipt.ToString());
    }

    [Fact]
    public async Task SideJobReviewQuotesOnlyTheLatestTenVisibleRowsBeforeApproval()
    {
        const string key = "redact-this-credential";
        _host.Configure(_host.Settings, key);
        var id = _host.CreateChat().Id;
        _host.Store.Append(id, new("system", "hidden policy"));
        for (var i = 0; i < 12; ++i)
            _host.Store.Append(id, new(i % 2 == 0 ? "user" : "assistant", $"Work row {i:D2}.\n{key}", Reasoning: "hidden reasoning"));
        _host.Store.AppendBatch(id, [
            new("assistant", "interrupted", IsError: true),
            new("assistant", "", [new("call", "read_file", """{"path":"private-tool"}""")]),
            new("tool", "private-tool", ToolCallId: "call", ToolName: "read_file")
        ]);
        string? detail = null;
        var handle = await _host.StartSideJobAsync(id, SideJobKind.Review, "Check assumptions", (request, _) =>
        {
            Assert.Equal("review", request.ToolName);
            detail = request.Details;
            _host.Store.Append(id, new("assistant", "Later message"));
            return Task.FromResult(true);
        }, Token);
        Assert.NotNull(handle);
        var receipt = await handle.Completion.WaitAsync(Token);
        Assert.Equal(SideJobKind.Review, receipt.Kind);
        Assert.Equal(SideJobStatus.Completed, receipt.Status);
        var request = Assert.Single(_provider.Requests);
        Assert.Empty(request.Tools);
        Assert.Equal(["system", "user"], request.Messages.Select(m => m.Role));
        var content = request.Messages[1].Content;
        Assert.Contains(content, detail);
        Assert.Contains("Check assumptions", content);
        Assert.DoesNotContain("Work row 01", content);
        Assert.DoesNotContain("hidden", content);
        Assert.DoesNotContain("Later message", content);
        Assert.DoesNotContain("private-tool", content);
        Assert.DoesNotContain("interrupted", content);
        Assert.DoesNotContain(key, content);
        var lines = content.Split('\n').Where(line => line.StartsWith('{')).ToArray();
        Assert.Equal(10, lines.Length);
        for (int i = 0; i < lines.Length; i++)
        {
            using var row = JsonDocument.Parse(lines[i]);
            Assert.Equal((i % 2 == 0) ? "user" : "assistant", row.RootElement.GetProperty("role").GetString());
            Assert.Equal($"Work row {i + 2:D2}.\n***", row.RootElement.GetProperty("text").GetString());
        }
    }

    [Fact]
    public async Task SideJobBackgroundAndReviewCanCoexistWithAPendingForegroundTurn()
    {
        var id = _host.CreateChat().Id;
        var foreground = Signal();
        var background = Signal();
        var review = Signal();
        var release = Signal();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(20));
        _provider.Respond = async (rows, ct) =>
        {
            string last = rows[^1].Content;
            if (last == "Parent is active") foreground.TrySetResult();
            else if (last == "Independent") background.TrySetResult();
            else if (last.Contains("Parent is active", StringComparison.Ordinal)) review.TrySetResult();
            await release.Task.WaitAsync(ct);
            return new("assistant", "Verified");
        };
        var parent = _host.SendAsync(id, "Parent is active", cancellationToken: lifetime.Token);
        await foreground.Task.WaitAsync(lifetime.Token);
        try
        {
            var a = await _host.StartSideJobAsync(id, SideJobKind.Background, "Independent", Allow, lifetime.Token);
            var b = await _host.StartSideJobAsync(id, SideJobKind.Review, "", Allow, lifetime.Token);
            Assert.NotNull(a);
            Assert.NotNull(b);
            await Task.WhenAll(background.Task, review.Task).WaitAsync(lifetime.Token);
            Assert.True(_host.ChatInUse(id));
            Assert.False(_host.TryStopSideJob(id, a.Id[..8]));
            Assert.False(_host.TryStopSideJob("wrong-parent", a.Id));
            Assert.True(_host.TryStopSideJob(id, a.Id));
            Assert.False(_host.TryStopSideJob(id, a.Id));
            Assert.Equal(SideJobStatus.Cancelled, (await a.Completion.WaitAsync(lifetime.Token)).Status);
            Assert.False(b.Completion.IsCompleted);
            Assert.False(parent.IsCompleted);
            Assert.Equal("Parent is active", _host.Store.Messages(id).Last().Content);
            _host.Pause.Engage("secret pause reason");
            release.SetResult();
            Assert.Equal(SideJobStatus.Completed, (await b.Completion.WaitAsync(lifetime.Token)).Status);
        }
        finally { release.TrySetResult(); }
        Assert.Equal("Verified", (await parent).Content);
        Assert.Equal(2, _host.Store.Messages(id).Count(m => m.Role is "assistant" or "user"));
        Assert.Equal(2, _host.Store.SideJobs(id).Count);
        Assert.Equal(2, _host.Store.Usage().Requests);
    }

    [Fact]
    public async Task SideJobFreshChatUsesNoToolsInChatModeAndRequiresReviewEvidence()
    {
        _host.Configure(_host.Settings with { Access = AccessMode.Chat });
        var id = _host.CreateChat(workspace: _workspace).Id;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.StartSideJobAsync(id, SideJobKind.Review, "", Allow, Token));
        var job = await _host.StartSideJobAsync(id, SideJobKind.Background, "Translate this", (request, _) =>
        {
            Assert.Contains("No tools", request.Details);
            Assert.DoesNotContain(_workspace, request.Details);
            return Task.FromResult(true);
        }, Token);
        Assert.NotNull(job);
        Assert.Equal(SideJobStatus.Completed, (await job.Completion.WaitAsync(Token)).Status);
        Assert.Empty(Assert.Single(_provider.Requests).Tools);
        Assert.Empty(_host.Store.Messages(id));
    }
}
