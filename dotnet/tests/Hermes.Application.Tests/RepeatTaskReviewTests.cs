using System.Text.Json;
using Hermes.Core;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Theory]
    [InlineData(1, "archive")]
    [InlineData(2, "archive")]
    [InlineData(1, "new-turn")]
    [InlineData(2, "new-turn")]
    [InlineData(1, "queue")]
    [InlineData(2, "queue")]
    [InlineData(1, "credential")]
    [InlineData(2, "credential")]
    [InlineData(1, "settings")]
    [InlineData(2, "settings")]
    [InlineData(1, "profile")]
    [InlineData(2, "profile")]
    [InlineData(1, "route")]
    [InlineData(2, "route")]
    [InlineData(1, "model")]
    [InlineData(2, "model")]
    [InlineData(1, "workspace")]
    [InlineData(2, "workspace")]
    [InlineData(1, "project-swap")]
    [InlineData(2, "project-swap")]
    [InlineData(1, "file-swap")]
    [InlineData(2, "file-swap")]
    [InlineData(1, "lease-swap")]
    [InlineData(2, "lease-swap")]
    public async Task RepeatTaskRechecksApprovalsAfterConcurrentChanges(int stage, string change)
    {
        if (OperatingSystem.IsWindows() && change is "project-swap" or "lease-swap") return;
        _host.ConfigureTemporary(_host.Settings, "initial-credential");
        string id = RepeatChat();
        int calls = 0;
        bool changed = false;
        var result = await _host.SuggestRoutineAsync(id, async (_, token) =>
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            if (++calls != stage) return true;
            switch (change)
            {
                case "archive": _host.Store.Archive(id, true); break;
                case "new-turn": _host.Store.Append(id, new("user", "new prompt")); break;
                case "queue": _host.Store.EnqueueInput(id, "new prompt", []); break;
                case "credential": _host.ConfigureTemporary(_host.Settings, "different-credential"); break;
                case "settings": _host.ConfigureTemporary(_host.Settings with { Access = AccessMode.Chat }); break;
                case "profile": _profile.Save(_profile.Load() with { DisabledToolsets = Toolset.Files }); break;
                case "route": _host.ConfigureTemporary(_host.Settings with { BaseUrl = "https://example.test/v1" }); break;
                case "model": _host.Store.SetModel(id, "different-model"); break;
                case "workspace": _host.Store.SetWorkspace(id, _root.CreateSubdirectory("second").FullName); break;
                case "project-swap":
                    Directory.Move(_workspace, _workspace + "-old");
                    Directory.CreateDirectory(_workspace);
                    File.Copy(Path.Join(_workspace + "-old", "status.md"), Path.Join(_workspace, "status.md"));
                    break;
                case "file-swap":
                    var path = Path.Join(_workspace, "status.md");
                    File.Move(path, path + ".original");
                    File.Copy(path + ".original", path);
                    break;
                case "lease-swap":
                    var lease = Directory.EnumerateFiles(Path.Join(_profile.Home, "leases")).Single();
                    File.Move(lease, lease + ".original");
                    File.WriteAllText(lease, "");
                    break;
            }
            changed = true;
            return true;
        }, Token);
        Assert.True(changed);
        Assert.Equal(stage, calls);
        Assert.Equal(stage - 1, _provider.Requests.Count);
        Assert.DoesNotContain("credential", result);
        Assert.Contains("No suggestion was saved", result);
        Assert.Empty(_host.Routines.Suggestions());
        Assert.Empty(_host.Routines.List());
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public async Task RepeatTaskHonorsCancellationAndPauseAcrossBothApprovals(int stage, bool pause)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var id = RepeatChat();
        int calls = 0;
        Task<bool> Review(ApprovalRequest request, CancellationToken token)
        {
            if (++calls == stage)
            {
                if (pause) _host.Pause.Engage();
                else lifetime.Cancel();
            }
            return Task.FromResult(true);
        }

        if (pause)
            await Assert.ThrowsAsync<DispatchPausedException>(() => _host.SuggestRoutineAsync(id, Review, lifetime.Token));
        else
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _host.SuggestRoutineAsync(id, Review, lifetime.Token));
        Assert.Equal(stage, calls);
        Assert.Equal(stage - 1, _provider.Requests.Count);
        Assert.Empty(_host.Routines.Suggestions());
        Assert.False(_host.ChatInUse(id));
    }

    [Fact]
    public async Task RepeatTaskCancellationDoesNotShareLateProviderResults()
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var id = RepeatChat();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<ChatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _provider.Respond = (_, _) =>
        {
            entered.SetResult();
            return finish.Task;
        };
        int reviews = 0;
        var run = _host.SuggestRoutineAsync(id, (_, _) => Task.FromResult(++reviews > 0), lifetime.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            lifetime.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(2), Token));
            Assert.False(_host.ChatInUse(id));
        }
        finally { finish.SetResult(new ChatMessage("assistant", RepeatProposal)); }
        Assert.Equal(1, reviews);
        Assert.Empty(_host.Routines.Suggestions());
    }

    [Fact]
    public async Task RepeatTaskTimeoutStopsWaitingEvenIfTheProviderIgnoresCancellation()
    {
        var id = RepeatChat();
        using var host = new AgentHost(_profile, _ => _provider) { RepeatTaskTimeout = TimeSpan.FromSeconds(1) };
        var finish = new TaskCompletionSource<ChatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _provider.Respond = (_, _) => finish.Task;
        int reviews = 0;
        try
        {
            string result = await host.SuggestRoutineAsync(id, (_, _) => Task.FromResult(++reviews > 0), Token)
                .WaitAsync(TimeSpan.FromSeconds(6), Token);
            Assert.Contains("not retried", result);
            Assert.False(host.ChatInUse(id));
        }
        finally { finish.SetResult(new ChatMessage("assistant", RepeatProposal)); }
        Assert.Equal(1, reviews);
        Assert.Single(_provider.Requests);
        Assert.Empty(host.Routines.Suggestions());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RepeatTaskCancellationReleasesAnUnansweredReviewAndBlocksConcurrentApproval(int stage)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var id = RepeatChat();
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var run = _host.SuggestRoutineAsync(id, (_, _) =>
        {
            if (++calls < stage) return Task.FromResult(true);
            opened.SetResult();
            return delayed.Task;
        }, lifetime.Token);
        try
        {
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.True(_host.ChatInUse(id));
            Assert.Contains("No suggestion was saved", await _host.SuggestRoutineAsync(id, Allow, Token));
            lifetime.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(2), Token));
            Assert.False(_host.ChatInUse(id));
        }
        finally { delayed.SetResult(true); }
        Assert.Equal(stage, calls);
        Assert.Equal(stage - 1, _provider.Requests.Count);
        Assert.Empty(_host.Routines.Suggestions());
    }

    [Fact]
    public async Task RepeatTaskBoundedExcerptAndPriceAreReviewedBeforeProviderCreation()
    {
        string id = RepeatChat(answer: new string('a', 1199) + "📌" + "omitted conclusion");
        string path = UsagePricing.FilePath(_profile);
        File.WriteAllText(path, """{"models":{"parent-model":{"input":10,"output":20}}}""");
        string review = "";
        var result = await _host.SuggestRoutineAsync(id, (request, _) =>
        {
            review = request.Details;
            File.WriteAllText(path, """{"models":{"parent-model":{"input":500,"output":2000}}}""");
            return Task.FromResult(true);
        }, Token);
        Assert.Contains("estimate changed", result);
        Assert.Contains("~$", review);
        Assert.DoesNotContain("omitted conclusion", review);
        Assert.DoesNotContain("private", review[(review.IndexOf("Exact task excerpt", StringComparison.Ordinal))..]);
        var excerpt = JsonElement.Parse(review.Split('\n')[^1]);
        Assert.True(excerpt.GetProperty("answer_shortened").GetBoolean());
        Assert.Equal(1199, excerpt.GetProperty("answer").GetString()!.Length);
        Assert.Empty(_routes);
        Assert.Empty(_provider.Requests);
        Assert.Empty(_host.Routines.Suggestions());
    }

    [Fact]
    public async Task RepeatTaskRejectsReplacedProjectAndChangedScopeOnLaterSchedulingReview()
    {
        string id = RepeatChat();
        await _host.SuggestRoutineAsync(id, Allow, Token);
        var suggestion = Assert.Single(_host.Routines.Suggestions());
        Assert.Null(_host.SuggestionBlocker(suggestion));
        _host.ConfigureTemporary(_host.Settings with { DisabledToolsets = Toolset.Files });
        Assert.NotNull(_host.SuggestionBlocker(suggestion));
        _host.ConfigureTemporary(_host.Settings with { DisabledToolsets = Toolset.None });
        Assert.Null(_host.SuggestionBlocker(suggestion));
        Directory.Move(_workspace, _workspace + "-old");
        Directory.CreateDirectory(_workspace);
        File.Copy(Path.Join(_workspace + "-old", "status.md"), Path.Join(_workspace, "status.md"));
        Assert.NotNull(_host.SuggestionBlocker(suggestion));
        Assert.Throws<InvalidOperationException>(() => _host.PreviewSuggestion(suggestion));
        Assert.Empty(_host.Routines.List());
        Assert.Single(_provider.Requests);
    }
}
