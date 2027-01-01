using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed class QueueTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesQueue-");
    private string Database => Path.Combine(_root.FullName, "conversations.db");
    private static readonly ChatAttachment Photo = new("test.png", "image/png", "AA+/");
    public void Dispose() => _root.Delete(true);

    [Fact]
    public void PendingTextAndAttachmentsSurviveReopenAndNeverEnterSearchOrExportBeforeSending()
    {
        string id, first;
        using (var store = new SessionStore(Database))
        {
            id = store.Create("Title", "project", "model").Id;
            store.SaveDraft(id, "Unsubmitted");
            first = store.EnqueueInput(id, "Unsubmitted", [Photo], "Unsubmitted").Id;
            Assert.Equal("", store.Get(id)!.Draft);
        }

        using var opened = new SessionStore(Database);
        Assert.Empty(opened.Messages(id));
        Assert.DoesNotContain("Unsubmitted", opened.ExportJson(id));
        Assert.Empty(opened.Search("Unsubmitted"));
        var summary = Assert.Single(opened.QueuedInputs(id));
        Assert.Equal(first, summary.Id);
        Assert.Equal(["test.png"], summary.FileNames);
        var item = opened.QueuedMessage(id, first);
        Assert.Equal("Unsubmitted", item.Content);
        Assert.Equal(Photo, Assert.Single(item.Attachments!));
        var claim = new QueueClaim(first, "model", "project");
        opened.AppendBatch(id, [new("system", "start"), item], claim);
        Assert.Empty(opened.QueuedInputs(id));
        Assert.Equal(Photo, Assert.Single(opened.Messages(id).Last().Attachments!));
        Assert.Throws<InvalidOperationException>(() => opened.AppendBatch(id, [item], claim));
        Assert.Equal(2, opened.Messages(id).Count);
    }

    [Fact]
    public void StaleDraftAndQueueFullKeepTheUserInput()
    {
        using var store = new SessionStore(Database);
        var id = store.Create().Id;
        store.SaveDraft(id, "Newer");
        Assert.Throws<InvalidOperationException>(() => store.EnqueueInput(id, "Old", [], "Old"));
        Assert.Empty(store.QueuedInputs(id));
        for (int i = 0; i < 12; i++) store.EnqueueInput(id, "input " + i, []);
        Assert.Throws<InvalidOperationException>(() => store.EnqueueInput(id, "Newer", [], "Newer"));
        Assert.Equal(12, store.QueuedInputs(id).Count);
        Assert.Equal("Newer", store.Get(id)!.Draft);
        Assert.Throws<ArgumentException>(() => store.EnqueueInput(id, " ", []));
        Assert.Throws<ArgumentException>(() => store.EnqueueInput(id, new string('A', 131073), []));
        Assert.Throws<ArgumentException>(() => store.EnqueueInput(id, "bad", [Photo, Photo, Photo, Photo, Photo, Photo]));
    }

    [Fact]
    public void EditsRevokeOldIdsAndPrioritizationDoesNotLoseTheOtherMessages()
    {
        using var store = new SessionStore(Database);
        var id = store.Create().Id;
        var a = store.EnqueueInput(id, "a", []);
        var b = store.EnqueueInput(id, "b", [Photo]);
        var old = store.QueuedMessage(id, b.Id);
        var stale = new QueueClaim(b.Id, null, null);
        Assert.Throws<InvalidOperationException>(() => store.AppendBatch(id, [old], stale));
        store.PrioritizeInput(id, b.Id);
        Assert.Equal([b.Id, a.Id], store.QueuedInputs(id).Select(i => i.Id));
        var changed = store.EditQueuedInput(id, b.Id, "revised");
        Assert.NotEqual(b.Id, changed);
        Assert.Throws<InvalidOperationException>(() => store.AppendBatch(id, [old], stale));
        Assert.Throws<InvalidOperationException>(() => store.RemoveQueuedInput(id, b.Id));
        var updated = store.QueuedMessage(id, changed);
        Assert.Equal("revised", updated.Content);
        Assert.Equal(Photo, Assert.Single(updated.Attachments!));
        store.RemoveQueuedInput(id, changed);
        Assert.Equal("a", Assert.Single(store.QueuedInputs(id)).Text);
    }

    [Fact]
    public void ClaimsMatchPayloadProfileAndProjectAndRollBackAfterInsertFailure()
    {
        using var store = new SessionStore(Database, "one");
        using var other = new SessionStore(Database, "two");
        var id = store.Create("Title", "proj", "model").Id;
        var item = store.EnqueueInput(id, "approved", [Photo]);
        var claim = new QueueClaim(item.Id, "model", "proj");
        var actual = store.QueuedMessage(id, item.Id);
        Assert.Throws<KeyNotFoundException>(() => other.QueuedInputs(id));
        Assert.Throws<KeyNotFoundException>(() => other.QueuedMessage(id, item.Id));
        Assert.Throws<KeyNotFoundException>(() => other.EnqueueInput(id, "overwrite", []));
        Assert.Throws<KeyNotFoundException>(() => other.AppendBatch(id, [actual], claim));
        Assert.Throws<InvalidOperationException>(() => store.AppendBatch(id, [actual with { Attachments = [] }], claim));
        Assert.Throws<InvalidOperationException>(() => store.AppendBatch(id, [actual with { Content = "changed" }], claim));
        Assert.Throws<InvalidOperationException>(() => store.AppendBatch(id, [actual], claim with { Model = "other" }));
        Assert.Throws<InvalidOperationException>(() => store.AppendBatch(id, [actual], claim with { Workspace = "elsewhere" }));
        Assert.Throws<ArgumentException>(() => store.AppendBatch(id, [new("", "bad"), actual], claim));
        Assert.Empty(store.Messages(id));
        Assert.Equal(item.Id, Assert.Single(store.QueuedInputs(id)).Id);
        store.Archive(id, true);
        Assert.Throws<InvalidOperationException>(() => store.AppendBatch(id, [actual], claim));
        store.Delete(id);
        using var db = new SqliteConnection($"Data Source={Database};Pooling=False");
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT COUNT(*) FROM queued_inputs";
        Assert.Equal(0L, query.ExecuteScalar());
    }

    [Fact]
    public async Task CompetingWritersAdmitTheSamePromptAtMostOnce()
    {
        using var one = new SessionStore(Database);
        using var two = new SessionStore(Database);
        var id = one.Create().Id;
        var item = one.EnqueueInput(id, "once", []);
        var message = two.QueuedMessage(id, item.Id);
        var claim = new QueueClaim(item.Id, null, null);
        var writers = new[] { one, two }.Select(store => Task.Run(() =>
        {
            try { store.AppendBatch(id, [message], claim); return true; }
            catch (InvalidOperationException) { return false; }
        }, TestContext.Current.CancellationToken));
        Assert.Single(await Task.WhenAll(writers), succeeded => succeeded);
        Assert.Equal("once", Assert.Single(two.Messages(id)).Content);
        Assert.Empty(one.QueuedInputs(id));
    }
}
