using Hermes.Context;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Fact]
    public async Task SideJobReviewFitsQuotedMultilingualEvidenceAndRedactsBeforeClipping()
    {
        const string key = "selected-credential";
        _host.Configure(_host.Settings with { ContextWindow = 4096, OutputTokens = 2048 }, key);
        var id = _host.CreateChat().Id;
        _host.Store.Append(id, new("user", "First invisible message"));
        _host.Store.Append(id, new("assistant", "Newest " + key + " " + new string('界', 13_000)));
        var handle = await _host.StartSideJobAsync(id, SideJobKind.Review, "Check the latest", Allow, Token);
        Assert.NotNull(handle);
        Assert.Equal(SideJobStatus.Completed, (await handle.Completion.WaitAsync(Token)).Status);
        var history = Assert.Single(_provider.Requests).Messages;
        Assert.Contains("Newest ***", history[1].Content);
        Assert.DoesNotContain("First invisible message", history[1].Content);
        Assert.DoesNotContain(key, history[1].Content);
        Assert.Contains("Check the latest", history[1].Content);
        Assert.InRange(ContextCompressor.EstimateTokens(history), 100, 2048);
    }

    [Fact]
    public async Task SideJobHardLimitIncludesTheFinalToolFreeRequest()
    {
        var id = _host.CreateChat(workspace: _workspace).Id;
        File.WriteAllText(Path.Join(_workspace, "item"), "result evidence\n");
        _provider.Respond = (_, _) =>
        {
            int n = _provider.Requests.Count;
            if (n >= 6) return Task.FromResult(new ChatMessage("assistant", "wrap-up answer"));
            return Task.FromResult(new ChatMessage("assistant", "", [new("id" + n, "read_file",
                $$"""{"path":"item","offset":{{n}}}""")]));
        };
        var job = await _host.StartSideJobAsync(id, SideJobKind.Background, "collect findings", Allow, Token);
        Assert.NotNull(job);
        var result = await job.Completion.WaitAsync(Token);
        Assert.Equal(SideJobStatus.Incomplete, result.Status);
        Assert.Equal(6, result.Requests);
        Assert.Equal(6, _provider.Requests.Count);
        Assert.Empty(_provider.Requests.Last().Tools);
        Assert.Null(result.Summary);
        Assert.Empty(_host.Store.Messages(id));
    }

    [Fact]
    public async Task SideJobRefusesAParentModelReplacementDuringApproval()
    {
        var id = _host.CreateChat().Id;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.StartSideJobAsync(id, SideJobKind.Background, "one",
            (_, _) =>
            {
                _host.ChooseChatModel(_host.ReviewProvider(id), "different-model");
                return Task.FromResult(true);
            }, Token));
        Assert.Empty(_host.Store.SideJobs(id));
        Assert.Empty(_routes);
    }

    [Fact]
    public async Task SideJobCompletionIncludesOnlyTheFinalSanitizedAnswer()
    {
        var id = _host.CreateChat(workspace: _workspace).Id;
        File.WriteAllText(Path.Join(_workspace, "item"), "captured workspace content\n");
        _provider.Respond = (rows, _) => Task.FromResult(rows[^1].Role == "tool"
            ? new ChatMessage("assistant", "Final src/Example.cs:21\nprivate draft\n" + rows[^1].Content + "\ninspect sources")
            : new("assistant", "private draft", [new("read", "read_file", """{"path":"item"}""")]));
        var handle = await _host.StartSideJobAsync(id, SideJobKind.Background, "inspect sources", Allow, Token);
        Assert.NotNull(handle);
        var receipt = await handle.Completion.WaitAsync(Token);
        Assert.Equal(SideJobStatus.Completed, receipt.Status);
        Assert.Contains("Final src/Example.cs:21", receipt.Summary);
        Assert.DoesNotContain("captured workspace content", receipt.Summary);
        Assert.DoesNotContain("private draft", receipt.Summary);
        Assert.DoesNotContain("inspect sources", receipt.Summary);
        Assert.Empty(_host.Store.Messages(id));
    }
}
