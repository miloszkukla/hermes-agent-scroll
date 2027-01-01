using Hermes.Core;
using Hermes.LocalModels;
using Hermes.Storage;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Fact]
    public async Task SideJobValidatesBeforeConsentAndDenialLeavesNoRecord()
    {
        var id = _host.CreateChat().Id;
        int approvals = 0;
        Task<bool> Decline(ApprovalRequest request, CancellationToken token)
        {
            approvals++;
            return Task.FromResult(false);
        }
        foreach (var input in new[] { "", " \t", "@file:copy", "@folder:sub", "hidden\u202e", new string('x', 4001), new string('界', 3000) })
            await Assert.ThrowsAsync<ArgumentException>(() => _host.StartSideJobAsync(id, SideJobKind.Background, input, Decline, Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _host.StartSideJobAsync(id, (SideJobKind)8, "okay", Decline, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.StartSideJobAsync(id, SideJobKind.Review, "", Decline, Token));
        Assert.Equal(0, approvals);
        Assert.Null(await _host.StartSideJobAsync(id, SideJobKind.Background, "unit task", Decline, Token));
        Assert.Equal(1, approvals);
        Assert.Empty(_host.Store.SideJobs(id));
        Assert.Empty(_routes);
    }

    [Fact]
    public async Task SideJobPauseAfterConsentRequiresExplicitResubmission()
    {
        var id = _host.CreateChat().Id;
        var error = await Assert.ThrowsAsync<DispatchPausedException>(() =>
            _host.StartSideJobAsync(id, SideJobKind.Background, "read", (_, _) =>
            {
                _host.Pause.Engage("private pause reason");
                return Task.FromResult(true);
            }, Token));
        Assert.DoesNotContain("private", error.Message);
        Assert.Empty(_routes);
        Assert.True(_host.Pause.Resume());
        Assert.Empty(_host.Store.SideJobs(id));
        Assert.Empty(_provider.Requests);
    }

    [Fact]
    public async Task SideJobRejectsChangedArchiveOrWorkspaceBeforeSending()
    {
        var id = _host.CreateChat(workspace: _workspace).Id;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _host.StartSideJobAsync(id, SideJobKind.Background, "read", (_, _) =>
            {
                Directory.Move(_workspace, _workspace + "-old");
                Directory.CreateDirectory(_workspace);
                return Task.FromResult(true);
            }, Token));
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
            _host.StartSideJobAsync(id, SideJobKind.Background, "read", (_, _) =>
            {
                _host.Configure(_host.Settings with { Access = AccessMode.Chat });
                return Task.FromResult(true);
            }, Token));
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
            _host.StartSideJobAsync(id, SideJobKind.Background, "read", (_, _) =>
            {
                _host.ArchiveChat(id, true);
                return Task.FromResult(true);
            }, Token));
        Assert.Empty(_host.Store.SideJobs(id));
        Assert.Empty(_routes);
    }

    [Fact]
    public async Task SideJobProtectsUnknownRoutesAndRejectsLocalGgufAfterRestart()
    {
        var unknown = _host.Store.Create(model: "imported");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _host.StartSideJobAsync(unknown.Id, SideJobKind.Background, "query", Allow, Token));
        if (!LocalServerSupport.IsSupported) return;
        var (model, engine) = LocalInputs();
        await using var live = await _host.StartLocalModelAsync(model, engine, Allow, token: Token);
        Assert.NotNull(live);
        var id = live.SessionId;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _host.StartSideJobAsync(id, SideJobKind.Background, "query", Allow, Token));
        await live.DisposeAsync();
        using var reopened = new AgentHost(_profile, options => { _routes.Enqueue(options); return _provider; });
        var branch = reopened.Store.Branch(id);
        foreach (var parent in new[] { id, branch.Id })
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                reopened.StartSideJobAsync(parent, SideJobKind.Background, "query", Allow, Token, "cloud"));
        Assert.Empty(_routes);
    }

    [Fact]
    public async Task SideJobForbidsWritesEvenIfTheModelRequestsThemAndHidesRawFailures()
    {
        var id = _host.CreateChat(workspace: _workspace).Id;
        _host.Configure(_host.Settings with { Fallbacks = new(Spare()) }, "provider-key");
        RequestTool("write_file", """{"path":"unapproved","content":"data"}""");
        var first = await _host.StartSideJobAsync(id, SideJobKind.Background, "attempt", Allow, Token);
        Assert.NotNull(first);
        var invalid = await first.Completion.WaitAsync(Token);
        Assert.Equal(SideJobStatus.Failed, invalid.Status);
        Assert.Null(invalid.Summary);
        Assert.False(File.Exists(Path.Join(_workspace, "unapproved")));
        Assert.Single(_provider.Requests);
        _provider.Respond = (_, _) => throw new HttpRequestException("private URL and provider-key",
            null, System.Net.HttpStatusCode.ServiceUnavailable);
        var next = await _host.StartSideJobAsync(id, SideJobKind.Background, "attempt", Allow, Token);
        Assert.NotNull(next);
        var failed = await next.Completion.WaitAsync(Token);
        Assert.Null(failed.Summary);
        Assert.Equal(SideJobStatus.Failed, failed.Status);
        Assert.Equal(2, _provider.Requests.Count);
        Assert.Equal(2, _routes.Count);
        Assert.All(_routes, options => Assert.False(options.AllowRequestRetries));
        Assert.Empty(_host.Store.Messages(id));
    }

    [Fact]
    public async Task SideJobIterationLimitSuppressesWrapUpAndPreviousToolOutput()
    {
        _host.Configure(_host.Settings with { SubagentIterations = 1 });
        var id = _host.CreateChat(workspace: _workspace).Id;
        File.WriteAllText(Path.Join(_workspace, "item"), "hidden evidence");
        _provider.Respond = (rows, _) => Task.FromResult(rows.Count == 2
            ? new ChatMessage("assistant", "", [new("id", "read_file", """{"path":"item"}""")])
            : new("assistant", "Not a complete answer"));
        var handle = await _host.StartSideJobAsync(id, SideJobKind.Background, "research", Allow, Token);
        Assert.NotNull(handle);
        var result = await handle.Completion.WaitAsync(Token);
        Assert.Equal(SideJobStatus.Incomplete, result.Status);
        Assert.Null(result.Summary);
        Assert.Empty(_provider.Requests.Last().Tools);
        Assert.Equal(2, _provider.Requests.Count);
    }
}
