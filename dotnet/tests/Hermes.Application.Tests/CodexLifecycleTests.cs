using Hermes.Codex;
using Hermes.Core;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Theory]
    [InlineData("before")]
    [InlineData("after")]
    [InlineData("missing")]
    [InlineData("foreign-message")]
    [InlineData("during-commit")]
    [InlineData("unexpected-exit")]
    [InlineData("hidden-answer")]
    [InlineData("unconfirmed-usage")]
    public async Task CodexRetiresTheThreadOnAnAmbiguousOrUnverifiedTurn(string reason)
    {
        var link = new FakeCodex();
        using var host = CodexHost(link);
        await using var chat = await OpenCodexChat(host);
        if (reason == "before") link.User = "another-user";
        if (reason == "missing") link.User = null;
        if (reason == "foreign-message") _host.Store.Append(chat.SessionId, new("user", "Intervening text"));
        if (reason == "unexpected-exit") link.Crash = true;
        if (reason == "unconfirmed-usage") link.UnconfirmedUsage = true;
        if (reason == "hidden-answer") link.Answer = "secret sk-abcdefghijklmnopqrstuvwxyz";
        link.OnTurn = () =>
        {
            if (reason == "after") link.Account = "another-workspace";
        };
        List<string> deltas = [];
        var callbacks = new TurnCallbacks(row =>
        {
            if (reason == "during-commit") _host.Store.Append(chat.SessionId, new("user", "Raced"));
        }, deltas.Add);
        var failure = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => chat.SendAsync("Question", callbacks, Token));
        Assert.DoesNotContain("sk-", failure.ToString());
        Assert.DoesNotContain("Simulated wire", failure.ToString());
        bool confirmed = reason is "after" or "hidden-answer";
        bool unknown = reason is "unexpected-exit" or "unconfirmed-usage";
        Assert.Equal(confirmed || unknown ? 1 : 0, link.Prompts.Count);
        Assert.Empty(deltas);
        Assert.False(chat.IsRunning);
        Assert.False(_host.ChatInUse(chat.SessionId));
        Assert.Equal(1, link.Disposals);
        var records = _host.Store.Usage();
        Assert.Equal(link.Prompts.Count, records.Requests);
        Assert.Equal(unknown ? 1 : 0, records.UnknownUsageRequests);
        Assert.Equal(confirmed ? new TokenUsage(11, 6, 3) : new TokenUsage(0, 0), records.Totals);
        Assert.DoesNotContain("sk-", _host.Store.ExportJson(chat.SessionId));
        Assert.DoesNotContain(_host.Store.Messages(chat.SessionId), m => m.Role == "assistant");
        Assert.Empty(_provider.Requests);
    }

    [Fact]
    public async Task CodexReportsMissingUsageWithoutConfusingTheNextKnownTurn()
    {
        var link = new FakeCodex { OmitUsage = true };
        using var host = CodexHost(link);
        await using var chat = await OpenCodexChat(host);
        await chat.SendAsync("First", token: Token);
        Assert.Equal(1, host.Store.Usage().UnknownUsageRequests);
        link.OmitUsage = false;
        await chat.SendAsync("Next", token: Token);
        var report = host.Store.Usage();
        Assert.Equal(2, report.Requests);
        Assert.Equal(1, report.UnknownUsageRequests);
        Assert.Equal(new TokenUsage(11, 6, 3), report.Totals);
        Assert.Equal(4, host.Store.Messages(chat.SessionId).Count);
    }

    [Fact]
    public async Task CodexCancelRejectsParallelInputAndNeverRespawns()
    {
        var link = new FakeCodex { Delay = true };
        using var host = CodexHost(link);
        await using var chat = await OpenCodexChat(host);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var turn = chat.SendAsync("First", token: cancel.Token);
        await link.Submitted.Task.WaitAsync(Token);
        Assert.Equal(1, _host.Store.Usage().UnknownUsageRequests);
        await Assert.ThrowsAsync<InvalidOperationException>(() => chat.SendAsync("Second", token: Token));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn);
        await chat.Completion.WaitAsync(Token);
        Assert.Equal(["First"], link.Prompts);
        Assert.Equal(1, link.Calls.Count(s => s == "turn/interrupt"));
        Assert.Equal(1, link.Launches);
        Assert.Equal(1, link.Disposals);
        Assert.Equal("First", Assert.Single(host.Store.Messages(chat.SessionId)).Content);
        Assert.Equal(1, _host.Store.Usage().Requests);
        Assert.Equal(1, _host.Store.Usage().UnknownUsageRequests);
        Assert.True(host.ReviewProvider(chat.SessionId).NeedsConfirmation);
    }

    [Fact]
    public async Task CodexLossWhileIdleReturnsTheSessionToProviderReview()
    {
        var link = new FakeCodex();
        using var host = CodexHost(link);
        await using var chat = await OpenCodexChat(host);
        link.Exit();
        await chat.Completion.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.False(chat.IsRunning);
        Assert.False(_host.ChatInUse(chat.SessionId));
        Assert.True(_host.ReviewProvider(chat.SessionId).NeedsConfirmation);
        Assert.Equal(1, link.Disposals);
        await Assert.ThrowsAsync<InvalidOperationException>(() => chat.SendAsync("Never", token: Token));
        Assert.Empty(link.Prompts);
    }

    [Fact]
    public async Task CodexOwnerShutdownInterruptsAnActiveTurnAndReleasesClaims()
    {
        var link = new FakeCodex { Delay = true };
        using var host = CodexHost(link);
        await using var chat = await OpenCodexChat(host);
        var turn = chat.SendAsync("Closing", token: Token);
        await link.Submitted.Task.WaitAsync(Token);
        await Task.Run(host.Dispose, Token).WaitAsync(TimeSpan.FromSeconds(6), Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn);
        Assert.Equal(1, link.Disposals);
        Assert.False(_host.ChatInUse(chat.SessionId));
        Assert.Equal("Closing", Assert.Single(_host.Store.Messages(chat.SessionId)).Content);
    }

    [Fact]
    public async Task CodexPauseBlocksChatAndLoginButAllowsReviewedSignOut()
    {
        var link = new FakeCodex();
        using var host = CodexHost(link);
        host.Pause.Engage(global: true);
        await Assert.ThrowsAsync<DispatchPausedException>(() => OpenCodexChat(host));
        await Assert.ThrowsAsync<DispatchPausedException>(() => host.CodexAccountAsync(TestCodexPath,
            CodexOperation.Login, AcceptCodex, (_, _) => Task.CompletedTask, Token));
        Assert.Equal(0, link.Reviews);
        var status = await host.CodexAccountAsync(TestCodexPath, CodexOperation.Logout, AcceptCodex, token: Token);
        Assert.Equal(new CodexStatus(false), status);
        Assert.Equal(1, link.Reviews);
        Assert.Null(link.User);
        Assert.Empty(host.Store.List());
    }

    [Fact]
    public async Task CodexPauseDuringApprovalCannotOpenAThread()
    {
        var link = new FakeCodex();
        using var host = CodexHost(link);
        await Assert.ThrowsAsync<DispatchPausedException>(() => host.StartCodexAsync(TestCodexPath, "demo-model", (_, _) =>
        {
            _host.Pause.Engage();
            return Task.FromResult(true);
        }, Token));
        Assert.Equal(0, link.Launches);
        Assert.Empty(host.Store.List());
    }

    [Fact]
    public async Task CodexNeverExpandsOrFallsBackAndResumesOnlyNewText()
    {
        var link = new FakeCodex();
        using var host = CodexHost(link);
        await using var chat = await OpenCodexChat(host);
        foreach (var text in new[] { " ", "text\u0000", "read\n\n--- Attached Context ---\nfile",
                     "sk-abcdefghijklmnopqrstuvwxyz", new string('é', 65537) })
            await Assert.ThrowsAnyAsync<ArgumentException>(() => chat.SendAsync(text, token: Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => chat.SendAsync("Never",
            new TurnCallbacks { OfferFallbacks = true }, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => chat.SendAsync("Never",
            new TurnCallbacks(Approve: AcceptCodex), Token));
        host.Pause.Engage();
        await Assert.ThrowsAsync<DispatchPausedException>(() => chat.SendAsync("Paused", token: Token));
        Assert.Empty(link.Prompts);
        Assert.Empty(host.Store.Messages(chat.SessionId));
        Assert.True(host.Pause.Resume());
        await chat.SendAsync("New text", token: Token);
        Assert.Equal(["New text"], link.Prompts);
    }
}
