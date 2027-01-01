using System.Text;
using System.Text.Json;

namespace Hermes.Tools.Tests;

public sealed partial class MemoryPlanTests
{
    [Fact]
    public async Task MutatingTheJournalArrayDuringLeaseAcquisitionCannotChangeWhatWasApproved()
    {
        var memory = new MemoryStore(Home);
        var plan = await Add("reviewed");
        Task apply;
        using (await LibraryLease.AcquireAsync(new FileAccessPolicy(Home), Token))
        {
            apply = memory.ApplyPlanAsync(plan, Token);
            Assert.False(apply.IsCompleted);
            "modified"u8.CopyTo(plan.Files[0].After);
            plan.Files[0] = new LibraryFile("memories/USER.md", null, "other"u8.ToArray());
        }
        await apply;
        Assert.Equal("reviewed", Assert.Single(memory.Read("memory")));
        Assert.Empty(memory.Read("user"));
    }

    [Fact]
    public async Task ConcurrentHumanChangesWhileWaitingForTheLibraryArePreserved()
    {
        var memory = new MemoryStore(Home);
        var path = Put("old note");
        var plan = await Stage(new { target = "memory", action = "remove", old_text = "note" });
        Task apply;
        using (await LibraryLease.AcquireAsync(new FileAccessPolicy(Home), Token))
        {
            apply = memory.ApplyPlanAsync(plan, Token);
            Assert.False(apply.IsCompleted);
            File.WriteAllText(path, "new note");
        }
        await Assert.ThrowsAsync<LibraryConflictException>(() => apply);
        Assert.Equal("new note", Assert.Single(memory.Read("memory")));
    }

    [Fact]
    public async Task CancellationPreventsBothStagingAndPublication()
    {
        var memory = new MemoryStore(Home);
        var path = Put("unchanged");
        var plan = await Add();
        var inbox = new Inbox();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var lease = await LibraryLease.AcquireAsync(new FileAccessPolicy(Home), Token);
        var applying = memory.ApplyPlanAsync(plan, cancel.Token);
        Assert.False(applying.IsCompleted);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => applying);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => memory.ApplyPlanAsync(plan, cancel.Token));
        var args = JsonSerializer.SerializeToElement(new { target = "memory", action = "add", content = "cancelled" });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => memory.ExecuteAsync(args, NoApproval, cancel.Token, inbox));
        Assert.Empty(inbox.Plans);
        Assert.Equal("unchanged", File.ReadAllText(path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwoApprovalsOfOneBaseCannotOverwriteOneAnother(bool existed)
    {
        if (existed) Put("original");
        var a = await Add("first");
        var b = await Add("second");
        var pending = new[] { a, b }.Select(plan => Task.Run(async () =>
        {
            try
            {
                await new MemoryStore(Home).ApplyPlanAsync(plan, Token);
                return Encoding.UTF8.GetString(plan.Files[0].After!);
            }
            catch (LibraryConflictException) { return null; }
        }, Token)).ToArray();
        var results = await Task.WhenAll(pending);
        Assert.Equal(Assert.Single(results.OfType<string>()), File.ReadAllText(PathFor("memory")));
        Assert.Single(results, value => value == null);
        Assert.Empty(Directory.GetFiles(Notes, ".hermes-tmp-*"));
    }
}
