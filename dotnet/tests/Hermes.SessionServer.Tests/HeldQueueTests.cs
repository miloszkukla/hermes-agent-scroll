using Hermes.Core;
using Hermes.Gateway;
using Microsoft.Data.Sqlite;

namespace Hermes.SessionServer.Tests;

public sealed class HeldQueueTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    static long SavedCount(LocalApi api)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(api.Host.Profile.Home, "api-sessions.db"),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT COUNT(*) FROM held_inputs";
        return (long)query.ExecuteScalar()!;
    }

    static async Task<(string Id, Events Events)> BeginAsync(LocalApi api, GatewayClient client)
    {
        api.Provider.Script = async call =>
        {
            if (api.Provider.Calls.Count > 1) return new ChatMessage("assistant", "ok");
            call.Delta("waiting");
            await Task.Delay(Timeout.Infinite, call.Token);
            throw new InvalidOperationException();
        };
        var id = (await client.CreateAsync(cancellationToken: Token)).Id;
        var events = new Events(client);
        await client.SubmitAsync(id, "start", cancellationToken: Token);
        await events.NextAsync("message.delta");
        return (id, events);
    }

    [Fact]
    public async Task HeldTransferAndImageSurviveOwnerRestartAndAnEditRemainsPaused()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        GatewayReceipt transfer, media, edit;
        var image = new ChatAttachment("one.gif", "image/gif", "R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==");
        await using (var client = await api.ConnectAsync())
        {
            var (id, events) = await BeginAsync(api, client);
            transfer = await client.SubmitAsync(id, "later", cancellationToken: Token);
            media = await client.SubmitImagesAsync(id, "caption", [image], cancellationToken: Token);
            await client.SteerQueuedAsync(transfer, Token);
            Assert.Equal(2, SavedCount(api));
            await client.InterruptAsync(id, true, Token);
            await events.NextAsync("message.complete");
            Assert.Equal(2, SavedCount(api));
        }

        await api.StartAsync();
        await using (var next = await api.ConnectAsync())
        {
            var budget = api.Registry.UnmountedBudget(_ => false);
            Assert.Equal(2, budget.Count);
            Assert.True(budget.Bytes > image.DataBase64.Length);
            var parked = await next.ResumeAsync(transfer.SessionId, Token);
            Assert.True(parked.QueueHeld);
            Assert.False(parked.IsRunning);
            Assert.Equal(["later", "caption"], parked.Pending.Select(p => p.Text));
            Assert.Equal("queued", (await next.ReceiptAsync(transfer, Token)).Status);
            edit = await next.ReplaceQueuedAsync(transfer, "updated", "edit", Token);
            var edited = await next.ResumeAsync(parked.Id, Token);
            Assert.True(edited.QueueHeld);
            Assert.Equal(["caption", "updated"], edited.Pending.Select(p => p.Text));
            Assert.Equal(2, SavedCount(api));
        }

        await api.StartAsync();
        await using var final = await api.ConnectAsync();
        var observed = new Events(final);
        var resumed = await final.ResumeAsync(transfer.SessionId, Token);
        Assert.True(resumed.QueueHeld);
        Assert.Single(api.Provider.Calls);
        Assert.Equal("cancelled", (await final.ReceiptAsync(transfer, Token)).Outcome);
        Assert.Equal(edit, await final.ReplaceQueuedAsync(transfer, "updated", "edit", Token));
        await final.ResumeQueueAsync(resumed.Id, Token);
        Assert.Equal(media.AdmissionId, (await observed.NextAsync("message.complete")).ReceiptId);
        Assert.Equal(edit.AdmissionId, (await observed.NextAsync("message.complete")).ReceiptId);
        Assert.Equal(0, SavedCount(api));
        Assert.Equal(image, Assert.Single(api.Provider.Calls.ElementAt(1).Messages[^1].Attachments!));
        Assert.Equal(3, api.Provider.Calls.Count);
    }

    [Fact]
    public async Task UnheldQueueSurvivesRestartWithOriginalImageAndRequiresExplicitRelease()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        var image = new ChatAttachment("one.gif", "image/gif", "R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==");
        GatewayReceipt message, caption;
        const string text = "Keep the exact text.\nNext line — café";
        await using (var client = await api.ConnectAsync())
        {
            var (id, _) = await BeginAsync(api, client);
            message = await client.SubmitAsync(id, text, "message", Token);
            caption = await client.SubmitImagesAsync(id, "caption", [image], "image", Token);
            Assert.Equal("queued", caption.Status);
            Assert.Equal(2, SavedCount(api));
            Assert.Single(api.Provider.Calls);
        }

        await api.StartAsync();
        await using var next = await api.ConnectAsync();
        var events = new Events(next);
        var parked = await next.ResumeAsync(message.SessionId, Token);
        Assert.True(parked.QueueHeld);
        Assert.False(parked.IsRunning);
        Assert.Equal([text, "caption"], parked.Pending.Select(p => p.Text));
        Assert.Equal(message, await next.SubmitAsync(parked.Id, text, "message", Token));
        Assert.Equal(caption, await next.SubmitImagesAsync(parked.Id, "caption", [image], "image", Token));
        var blocked = await Assert.ThrowsAsync<GatewayRpcException>(() => next.SubmitAsync(parked.Id, "new", "new", Token));
        Assert.Equal("queue_held", blocked.Message);
        Assert.Single(api.Provider.Calls);
        await next.ResumeQueueAsync(parked.Id, Token);
        Assert.Equal(message.AdmissionId, (await events.NextAsync("message.complete")).ReceiptId);
        Assert.Equal(caption.AdmissionId, (await events.NextAsync("message.complete")).ReceiptId);
        Assert.Equal(image, Assert.Single(api.Provider.Calls.Last().Messages[^1].Attachments!));
        Assert.Equal("terminal", (await next.SubmitAsync(parked.Id, text, "message", Token)).Status);
        Assert.Equal(3, api.Provider.Calls.Count);
        Assert.Equal(0, SavedCount(api));
    }

    [Fact]
    public async Task AdmissionStorageFailureLeavesOldInputAndReceiptUntouched()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var (id, events) = await BeginAsync(api, client);
        var original = await client.SubmitAsync(id, "pending", cancellationToken: Token);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(api.Host.Profile.Home, "api-sessions.db"), Pooling = false
        }.ToString());
        db.Open();
        using var inject = db.CreateCommand();
        inject.CommandText = """
            CREATE TRIGGER reject_hold BEFORE INSERT ON held_inputs
            BEGIN SELECT RAISE(FAIL, 'test only'); END;
            """;
        inject.ExecuteNonQuery();
        await Assert.ThrowsAsync<GatewayRpcException>(() => client.SubmitAsync(id, "retry", "retry", Token));
        await Assert.ThrowsAsync<GatewayRpcException>(() => client.ReplaceQueuedAsync(original, "edit", "edit", Token));
        Assert.Equal("queued", (await client.ReceiptAsync(original, Token)).Status);
        await client.InterruptAsync(id, true, Token);
        Assert.Equal("interrupted", (await events.NextAsync("message.complete")).Payload.GetProperty("status").GetString());
        Assert.True((await client.ResumeAsync(id, Token)).QueueHeld);
        Assert.Equal(1, SavedCount(api));
        Assert.Single(api.Provider.Calls);
        inject.CommandText = "DROP TRIGGER reject_hold";
        inject.ExecuteNonQuery();
        var retry = await client.ReplaceQueuedAsync(original, "edit", "edit", Token);
        Assert.Equal("queued", retry.Status);
        Assert.Equal("edit", Assert.Single((await client.ResumeAsync(id, Token)).Pending).Text);
        Assert.Equal(1, SavedCount(api));
    }

    [Fact]
    public async Task CancelAndDeleteRetireSavedPayloadsWithoutStartingHeldWork()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var (id, events) = await BeginAsync(api, client);
        var first = await client.SubmitAsync(id, "waiting", cancellationToken: Token);
        await client.SubmitAsync(id, "also waiting", cancellationToken: Token);
        await client.InterruptAsync(id, true, Token);
        await events.NextAsync("message.complete");
        Assert.Equal(2, SavedCount(api));
        Assert.Throws<InvalidOperationException>(() => api.Registry.BeginTurn(id));
        await client.CancelAsync(first, Token);
        Assert.Equal(1, SavedCount(api));
        await client.DetachAsync(id, Token);
        api.Registry.Delete(id);
        Assert.Equal(0, SavedCount(api));
        Assert.Null(api.Registry.Get(id));
        Assert.Single(api.Provider.Calls);
    }

    [Fact]
    public async Task FullQueueAllowsAReplacementAndNewInputResumesItAfterCancellation()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var (id, events) = await BeginAsync(api, client);
        var queued = new List<GatewayReceipt>();
        for (var index = 0; index < 12; index++)
            queued.Add(await client.SubmitAsync(id, $"item {index}", cancellationToken: Token));
        await client.InterruptAsync(id, true, Token);
        await events.NextAsync("message.complete");
        var full = await Assert.ThrowsAsync<GatewayRpcException>(() => client.SubmitAsync(id, "extra", cancellationToken: Token));
        Assert.Equal("queue_full", full.Message);
        var replaced = await client.ReplaceQueuedAsync(queued[0], "edited", "edit", Token);
        Assert.Equal("queued", replaced.Status);
        Assert.Equal(12, SavedCount(api));
        Assert.True((await events.NextAsync("message.complete")).IsQueueSettlement);
        foreach (var old in queued.Skip(1))
        {
            await client.CancelAsync(old, Token);
            Assert.True((await events.NextAsync("message.complete")).IsQueueSettlement);
        }
        Assert.Equal(1, SavedCount(api));
        var newInput = await client.SubmitAsync(id, "resume", cancellationToken: Token);
        Assert.Equal(replaced.AdmissionId, (await events.NextAsync("message.complete")).ReceiptId);
        Assert.Equal(newInput.AdmissionId, (await events.NextAsync("message.complete")).ReceiptId);
        Assert.Equal(0, SavedCount(api));
        Assert.Equal(3, api.Provider.Calls.Count);
    }

    [Fact]
    public void BudgetAppliesAcrossSessionsAndChargesOnlyTheDifferenceForEdits()
    {
        const int cap = 64 * 1024 * 1024;
        Assert.True(new QueueUsage(cap - 20, 3071).Fits(11, 20, null));
        Assert.False(new QueueUsage(cap - 20, 3071).Fits(11, 21, null));
        Assert.False(new QueueUsage(100, 3072).Fits(0, 1, null));
        Assert.False(new QueueUsage(100, 12).Fits(12, 1, null));
        Assert.True(new QueueUsage(cap, 3072).Fits(12, 100, 100));
        Assert.False(new QueueUsage(cap, 3072).Fits(12, 101, 100));
    }
}
