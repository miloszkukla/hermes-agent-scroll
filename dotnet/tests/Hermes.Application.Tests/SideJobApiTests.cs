using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Fact]
    public async Task SideJobApiReservationHasNoPublicReceiptAndCannotBeReplayed()
    {
        const string key = "temporary-owner-key";
        _host.Configure(_host.Settings with { Access = AccessMode.Chat, Fallbacks = new(Spare()) }, key);
        var id = _host.Store.Create(model: "foreign", workspace: _workspace, apiManaged: true).Id;
        string nonce = Guid.NewGuid().ToString("N");
        using var guard = new ApiBackgroundWorkspace(_profile, _workspace);
        _provider.Respond = (_, _) => Task.FromResult(new ChatMessage("assistant", "Private answer " + key));
        Task<string> Start(string operation, string project, bool review = false) =>
            _host.RunApiBackgroundAsync(id, project, "New task", review, operation, Token, guard);
        Assert.Throws<KeyNotFoundException>(() => { _ = Start(nonce, _workspace + "-other"); });
        Assert.Throws<InvalidOperationException>(() => { _ = Start(nonce, _workspace, true); });
        Assert.Throws<ArgumentException>(() => { _ = Start("not-a-server-id", _workspace); });
        await Assert.ThrowsAsync<KeyNotFoundException>(() => _host.StartSideJobAsync(id, SideJobKind.Background, "no", Allow, Token));
        Assert.Empty(_routes);
        var response = await Start(nonce, _workspace);
        Assert.Equal("Private answer ***", response);
        Assert.False(_host.TryStopSideJob(id, nonce));
        Assert.Null(_host.Store.SideJob(id, nonce));
        Assert.Empty(_host.Store.SideJobs(id));
        Assert.Empty(_host.Store.Messages(id));
        Assert.Equal(1, _host.Store.Usage().Requests);
        Assert.Equal("local", Assert.Single(_routes).Model);
        Assert.Equal(["read_file", "search_files"], Assert.Single(_provider.Requests).Tools);
        Assert.Throws<InvalidOperationException>(() => { _ = Start(nonce, _workspace); });
        Assert.Single(_routes);
    }

    [Fact]
    public async Task SideJobApiReviewFreezesHistoryDuringSynchronousAdmissionAndUsesOnlyActiveRoute()
    {
        var id = _host.Store.Create(workspace: _workspace, apiManaged: true).Id;
        await _host.SendAsync(id, "Earlier question", cancellationToken: Token,
            workspaceOnly: true, expectedWorkspace: _workspace);
        var reading = Signal();
        var release = Signal();
        _provider.Respond = async (rows, ct) =>
        {
            if (rows[^1].Content == "Ordinary turn") return new("assistant", "Additional message");
            reading.SetResult();
            await release.Task.WaitAsync(ct);
            return new("assistant", "Viewer-only report");
        };
        var task = _host.RunApiBackgroundAsync(id, _workspace, "", true, Guid.NewGuid().ToString("N"), Token);
        try
        {
            await reading.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.Throws<SideJobBusyException>(() =>
            {
                _ = _host.RunApiBackgroundAsync(id, _workspace, "second", false, Guid.NewGuid().ToString("N"), Token);
            });
            Assert.False(_host.ChatInUse(id));
            await _host.SendAsync(id, "Ordinary turn", cancellationToken: Token,
                workspaceOnly: true, expectedWorkspace: _workspace);
        }
        finally { release.TrySetResult(); }
        Assert.Equal("Viewer-only report", await task.WaitAsync(Token));
        var review = _provider.Requests.ToArray()[1];
        Assert.Contains("Earlier question", review.Messages[^1].Content);
        Assert.DoesNotContain("Ordinary turn", review.Messages[^1].Content);
        Assert.DoesNotContain(_host.Store.Messages(id), m => m.Content.Contains("Viewer-only", StringComparison.Ordinal));
        Assert.Empty(_host.Store.SideJobs(id));
        Assert.Equal(3, _host.Store.Usage().Requests);
    }

    [Fact]
    public async Task SideJobApiCallerCancellationDetachesUncooperativeProviderAndKeepsParentBusyOnlyForSideRequests()
    {
        var provider = new DelayedSideProvider();
        using var host = new AgentHost(_profile, _ => provider);
        var id = host.Store.Create(workspace: _workspace, apiManaged: true).Id;
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var operation = Guid.NewGuid().ToString("N");
        var task = host.RunApiBackgroundAsync(id, _workspace, "one", false, operation, scope.Token);
        try
        {
            await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.False(host.TryStopSideJob(id, operation));
            await scope.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5), Token));
            Assert.True(provider.SawCancellation.IsCancellationRequested);
            Assert.False(provider.Ended.Task.IsCompleted);
            Assert.False(host.ChatInUse(id));
            Assert.Throws<SideJobBusyException>(() =>
            {
                _ = host.RunApiBackgroundAsync(id, _workspace, "another", false, Guid.NewGuid().ToString("N"), Token);
            });
            Assert.Empty(host.Store.SideJobs(id));
            Assert.Equal(1, host.Store.Usage().Requests);
        }
        finally { provider.Release.TrySetResult(); }
        await provider.Ended.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
    }

    [Fact]
    public void SideJobApiAdmissionRefusesPrivateRoutesRevokedFilesOrAReplacedLaunchFolder()
    {
        var unmanaged = _host.CreateChat(workspace: _workspace).Id;
        var id = _host.Store.Create(workspace: _workspace, apiManaged: true).Id;
        using var guard = new ApiBackgroundWorkspace(_profile, _workspace);
        void Dispatch(string session)
        {
            _ = _host.RunApiBackgroundAsync(session, _workspace, "task", false, Guid.NewGuid().ToString("N"), Token, guard);
        }
        Assert.Throws<KeyNotFoundException>(() => Dispatch(unmanaged));
        _host.Configure(_host.Settings with { DisabledToolsets = Toolset.Files });
        Assert.Throws<InvalidOperationException>(() => Dispatch(id));
        _host.Configure(_host.Settings with { DisabledToolsets = Toolset.None });
        Directory.Move(_workspace, _workspace + "-prior");
        Directory.CreateDirectory(_workspace);
        Assert.Throws<InvalidOperationException>(guard.Check);
        Assert.Throws<InvalidOperationException>(() => Dispatch(id));
        Assert.Empty(_routes);
    }
}
