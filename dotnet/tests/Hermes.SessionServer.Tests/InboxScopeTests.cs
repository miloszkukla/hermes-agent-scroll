using Hermes.Gateway;
using Hermes.Routines;

namespace Hermes.SessionServer.Tests;

public sealed class InboxScopeTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SilentResultsAndDuplicateRegistryLinksDoNotRepublishAndAnOutageLeavesChatNavigationAvailable()
    {
        await using var api = new LocalApi();
        string path = Path.Join(api.Host.Profile.Home, "api-routines.db");
        var jobs = new RoutineScheduler(path, (job, context, _) =>
        {
            var chat = api.Registry.CreateJob(job.Name, context.RunId);
            context.LinkSession(chat.Id);
            return Task.FromResult(job.Prompt);
        });
        await api.StartAsync(apiJobs: jobs);
        var ordinary = api.Registry.Create("ordinary");
        var digest = jobs.Create(new("Digest", "Brief result", "every 1h"));
        var run = await jobs.RunNowAsync(digest.Id, Token);
        var silent = jobs.Create(new("Quiet", "[SILENT]", "every 1h"));
        var ignored = await jobs.RunNowAsync(silent.Id, Token);
        Assert.Throws<InvalidOperationException>(() => api.Registry.CreateJob("Duplicate", run.Id));
        Assert.Equal(3, api.Registry.List().Count);
        await using var viewer = await api.ConnectAsync();
        var item = Assert.Single((await viewer.ListInboxAsync(cancellationToken: Token)).Items);
        Assert.Equal(run.SessionId, item.SessionId);
        await Assert.ThrowsAsync<GatewayRpcException>(() => viewer.SetInboxReadAsync(ignored.SessionId!, cancellationToken: Token));
        Assert.True(Assert.Single(await viewer.ListAsync(item.SessionId, Token)).Unread);

        File.Move(path, path + ".offline");
        try
        {
            await Assert.ThrowsAsync<GatewayRpcException>(() => viewer.ListInboxAsync(cancellationToken: Token));
            await Assert.ThrowsAsync<GatewayRpcException>(() => viewer.SetInboxReadAsync(item.SessionId, cancellationToken: Token));
            Assert.Equal(ordinary.Id, Assert.Single(await viewer.ListAsync("ordinary", Token)).Id);
            Assert.Equal(ordinary.Id, (await viewer.ResumeAsync(ordinary.Id, Token)).Id);
            Assert.False(File.Exists(path));
        }
        finally { File.Move(path + ".offline", path); }
        Assert.True(Assert.Single((await viewer.ListInboxAsync(cancellationToken: Token)).Items).Unread);
        Assert.Empty(api.Provider.Calls);
    }

    [Theory]
    [InlineData("original")]
    [InlineData("reopened")]
    [InlineData("other-profile")]
    public async Task EmbeddingRequiresTheApiJobStoreForThisProfile(string source)
    {
        await using var api = new LocalApi();
        var path = source == "other-profile" ? Path.Join(api.Root.FullName, "other", "api-routines.db") : api.Host.Profile.RoutinesPath;
        var scheduler = source == "original" ? api.Host.Routines : new RoutineScheduler(path, (_, _) => Task.FromResult("Ignored"));
        await Assert.ThrowsAsync<ArgumentException>(() => api.StartAsync(apiJobs: scheduler));
        Assert.Empty(api.Provider.Calls);
    }
}
