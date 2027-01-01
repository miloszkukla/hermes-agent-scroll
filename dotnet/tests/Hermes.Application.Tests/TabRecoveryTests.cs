namespace Hermes.Application.Tests;

public sealed partial class SessionRetentionTests
{
    [Fact]
    public void TabRecoveryIsScopedToTheExactArchiveAndHost()
    {
        string id = _host.CreateInteractiveChat().Id;
        using var other = new AgentHost(_profile);
        var choice = _host.Sessions.Capture(id);
        Assert.Throws<InvalidOperationException>(() => other.ArchiveInteractiveChat(choice));
        var receipt = _host.ArchiveInteractiveChat(choice);
        Assert.True(_host.Store.Get(id)!.Archived);
        Assert.False(other.TryUndoArchive(receipt));
        Assert.True(HasArchiveStamp(id));
        Assert.True(_host.TryUndoArchive(receipt));
        Assert.False(HasArchiveStamp(id));
        Assert.False(_host.Store.Get(id)!.Archived);
        Assert.False(_host.TryUndoArchive(receipt));
        Assert.Throws<InvalidOperationException>(() => _host.ArchiveInteractiveChat(choice));
        var later = _host.ArchiveInteractiveChat(_host.Sessions.Capture(id));
        Assert.False(_host.TryUndoArchive(receipt));
        Assert.True(_host.TryUndoArchive(later));
    }

    private bool HasArchiveStamp(string id)
    {
        using var db = Open(_profile.SessionsPath);
        using var command = db.CreateCommand();
        command.CommandText = "SELECT 1 FROM retention_origins WHERE session_id=$id AND archived_at IS NOT NULL";
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteScalar() != null;
    }

    [Theory]
    [InlineData("cycle")]
    [InlineData("rename")]
    [InlineData("pin")]
    [InlineData("delete")]
    [InlineData("lost revision")]
    [InlineData("api")]
    public void TabRecoveryRejectsChangedOrUnverifiableArchives(string change)
    {
        string id = _host.CreateInteractiveChat().Id;
        var receipt = _host.ArchiveInteractiveChat(_host.Sessions.Capture(id));
        using var other = new AgentHost(_profile);
        switch (change)
        {
            case "cycle":
                other.ArchiveChat(id, false);
                other.ArchiveInteractiveChat(id, true);
                break;
            case "rename": other.Store.Rename(id, "changed"); break;
            case "pin": other.Store.Pin(id, true); break;
            case "delete": other.DeleteChat(id); break;
            case "lost revision": Sql("DELETE FROM selection_revisions WHERE session_id=$id", id); break;
            case "api": Sql("INSERT INTO api_managed(session_id) VALUES($id)", id); break;
        }
        Assert.False(_host.TryUndoArchive(receipt));
        if (change == "delete") Assert.Null(_host.Store.Get(id));
        else Assert.True(_host.Store.Get(id)!.Archived);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TabRecoveryRequiresBothRevisionTransitions(bool restoring)
    {
        string id = _host.CreateInteractiveChat().Id;
        var choice = _host.Sessions.Capture(id);
        var receipt = restoring ? _host.ArchiveInteractiveChat(choice) : null;
        Sql("DROP TRIGGER stale_session_selection");
        if (receipt == null) Assert.Throws<InvalidOperationException>(() => _host.ArchiveInteractiveChat(choice));
        else Assert.Throws<InvalidOperationException>(() => _host.TryUndoArchive(receipt));
        Assert.Equal(restoring, _host.Store.Get(id)!.Archived);
    }

    [Fact]
    public async Task TabRecoverySettlesOnlyOneConcurrentRequest()
    {
        string id = _host.CreateInteractiveChat().Id;
        var archive = _host.ArchiveInteractiveChat(_host.Sessions.Capture(id));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> TryOnce()
        {
            await gate.Task;
            try { return _host.TryUndoArchive(archive); }
            catch (IOException) { return false; }
        }
        var attempts = Enumerable.Range(0, 4).Select(_ => TryOnce()).ToArray();
        gate.SetResult();
        Assert.Single(await Task.WhenAll(attempts), restored => restored);
        Assert.False(_host.Store.Get(id)!.Archived);
        Assert.False(_host.TryUndoArchive(archive));
    }

    [Fact]
    public void TabRecoveryKeepsDraftAndQueueAndAllowsRetryAfterBusyClaim()
    {
        string id = _host.CreateInteractiveChat().Id;
        _host.Store.Append(id, new("user", "original"));
        var queued = _host.Store.EnqueueInput(id, "later", []);
        var receipt = _host.ArchiveInteractiveChat(_host.Sessions.Capture(id));
        using var other = new AgentHost(_profile);
        other.Store.SaveDraft(id, "changed by another client");
        using (other.ClaimSelected(id))
            Assert.Throws<IOException>(() => _host.TryUndoArchive(receipt));
        Assert.True(_host.TryUndoArchive(receipt));
        Assert.Equal("changed by another client", _host.Store.Get(id)!.Draft);
        Assert.Equal(queued.Id, Assert.Single(_host.Store.QueuedInputs(id)).Id);
        Assert.Equal("original", Assert.Single(_host.Store.Messages(id)).Content);
    }
}
