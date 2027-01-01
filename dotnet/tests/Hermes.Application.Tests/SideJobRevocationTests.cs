using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task SideJobLosesItsAuthorityWhenParentIsDeletedOrArchivedEvenIfImmediatelyRestored(bool remove, bool anotherClient)
    {
        var provider = new DelayedSideProvider();
        using var host = new AgentHost(_profile, _ => provider);
        using var other = new AgentHost(_profile);
        var id = host.CreateChat(workspace: _workspace).Id;
        var job = await host.StartSideJobAsync(id, SideJobKind.Background, "read the project", Allow, Token);
        Assert.NotNull(job);
        try
        {
            await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            var operatorHost = anotherClient ? other : host;
            if (remove) operatorHost.DeleteChat(id);
            else
            {
                operatorHost.ArchiveChat(id, true);
                operatorHost.ArchiveChat(id, false);
            }
            var terminal = await job.Completion.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.Equal(SideJobStatus.Cancelled, terminal.Status);
            Assert.Null(terminal.Summary);
            Assert.True(provider.SawCancellation.IsCancellationRequested);
            Assert.False(provider.Ended.Task.IsCompleted);
            provider.Release.SetResult();
            await provider.Ended.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            if (remove)
            {
                Assert.Null(host.Store.Get(id));
                Assert.Empty(host.Store.SideJobs(id));
            }
            else
            {
                Assert.Equal(terminal, host.Store.SideJob(id, job.Id));
                Assert.Empty(host.Store.Messages(id));
            }
            Assert.Equal(1, provider.Calls);
        }
        finally { provider.Release.TrySetResult(); }
    }

    [Fact]
    public async Task SideJobRechecksWorkspaceIdentityAfterTheModelRequestsARead()
    {
        var id = _host.CreateChat(workspace: _workspace).Id;
        _provider.Respond = async (_, ct) =>
        {
            Directory.Move(_workspace, _workspace + "-old");
            Directory.CreateDirectory(_workspace);
            await File.WriteAllTextAsync(Path.Join(_workspace, "item"), "replacement private data", ct);
            return new("assistant", "", [new("read", "read_file", """{"path":"item"}""")]);
        };
        var job = await _host.StartSideJobAsync(id, SideJobKind.Background, "inspect", Allow, Token);
        Assert.NotNull(job);
        var receipt = await job.Completion.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.NotEqual(SideJobStatus.Completed, receipt.Status);
        Assert.Null(receipt.Summary);
        Assert.Single(_provider.Requests);
        Assert.Empty(_host.Store.Messages(id));
    }
}
