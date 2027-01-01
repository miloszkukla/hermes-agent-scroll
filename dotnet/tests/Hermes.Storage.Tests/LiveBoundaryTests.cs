using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed class LiveBoundaryTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesLiveBoundary-");
    private readonly SessionStore _store;
    private readonly SessionStore _other;
    private readonly string _id;
    private string Database => Path.Join(_root.FullName, "conversations.db");

    public LiveBoundaryTests()
    {
        _store = new SessionStore(Database);
        _other = new SessionStore(Database);
        _id = _store.CreateBound(null, _root.FullName, "test-model", new("local", "origin")).Id;
    }

    public void Dispose()
    {
        _other.Dispose();
        _store.Dispose();
        _root.Delete(true);
    }

    [Fact]
    public void LiveBoundaryPreservesDraftAndMetadataWithoutReadingHiddenContent()
    {
        var before = _store.ReadLiveBoundary(_id);
        _other.SaveDraft(_id, "unsent");
        _other.Pin(_id, true);
        _other.AddUsage(_id, 40, 4);
        _other.EnsureSystemPrompt(_id, "hidden prompt");
        Assert.Equal(before, _store.ReadLiveBoundary(_id));
        Assert.Equal(0, before.LastSequence);
        Assert.Equal("test-model", before.Model);
        Assert.Equal(_root.FullName, before.Workspace);
        Assert.Equal(new SessionRoute("local", "origin"), before.Route);
        var user = Assert.Single(_store.AppendBatch(_id, [new("user", "question")], null, null, expectedLive: before));
        Assert.Equal(user.Sequence, _store.ReadLiveBoundary(_id).LastSequence);
        Assert.Equal("unsent", _store.Get(_id)!.Draft);
        using var foreign = new SessionStore(Database, "different");
        Assert.Throws<KeyNotFoundException>(() => foreign.ReadLiveBoundary(_id));
        Assert.Throws<KeyNotFoundException>(() => _store.ReadLiveBoundary(_store.Create(apiManaged: true).Id));
    }

    [Theory]
    [InlineData("api")]
    [InlineData("queue")]
    [InlineData("goal")]
    [InlineData("archive")]
    [InlineData("delete")]
    [InlineData("model")]
    [InlineData("other turn")]
    public void ChangedAdmissionRejectsBeforeSavingAnyReviewedInput(string change)
    {
        var selection = _store.ReadLiveBoundary(_id);
        switch (change)
        {
            case "api":
                using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString()))
                {
                    db.Open();
                    using var command = db.CreateCommand();
                    command.CommandText = "INSERT INTO api_managed(session_id) VALUES($id)";
                    command.Parameters.AddWithValue("$id", _id);
                    command.ExecuteNonQuery();
                }
                break;
            case "queue": _other.EnqueueInput(_id, "pending question", []); break;
            case "goal": _other.BeginGoalRun(_id, _other.SetGoal(_id, "check", 2).Revision); break;
            case "archive": _other.Archive(_id, true); break;
            case "delete": _other.Delete(_id); break;
            case "model": _other.SetModel(_id, "other-model"); break;
            case "other turn": _other.Append(_id, new("user", "private turn")); break;
        }
        var error = Assert.Throws<InvalidOperationException>(() => _store.AppendBatch(_id,
            [new("system", "instructions"), new("user", "rejected question")], null, null, "rejected title",
            expectedLive: selection));
        Assert.Contains("Review it before sharing again", error.Message);
        if (change == "delete") Assert.Null(_store.Get(_id));
        else Assert.Equal("New chat", _store.Get(_id)!.Title);
        Assert.DoesNotContain(_store.Messages(_id), x => x.Content == "rejected question" || x.Content == "instructions");
        if (change == "queue") Assert.Equal("pending question", Assert.Single(_store.QueuedInputs(_id)).Text);
    }
}
