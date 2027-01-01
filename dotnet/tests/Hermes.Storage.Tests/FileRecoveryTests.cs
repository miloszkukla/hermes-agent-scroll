using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed partial class RetentionTests
{
    private static RecoveryScope Recovery(SessionStore owner, string id) =>
        new(owner.SelectPrivate(id, idOnly: true, exact: true), new string('a', 64));

    private static RecoveryMetadata Keep(SessionStore owner, RecoveryScope scope, byte[]? body = null, Action? check = null) =>
        owner.RetainFile(scope, new string('b', 64), Guid.NewGuid().ToString("N"), "version.md",
            DateTimeOffset.UtcNow, body ?? "retained-marker"u8.ToArray(), check ?? (() => { }));

    [Fact]
    public void FileRecoveryIsExcludedFromSearchAndPreventsRemovalUntilForgotten()
    {
        string id = Chat();
        _store.AppendBatch(id, [new("user", "question"), new("assistant", "answer")]);
        var file = Keep(_store, Recovery(_store, id));
        Assert.Empty(_store.Search("retained-marker"));
        Assert.Throws<InvalidOperationException>(() => _peer.Delete(id));
        _store.ArchiveInteractive(id, true);
        Assert.Empty(Review());
        Assert.Throws<InvalidOperationException>(() => _peer.Delete(id));
        _store.ArchiveInteractive(id, false);
        var original = Recovery(_peer, id);
        Assert.Equal(file, Assert.Single(_peer.RecoveryList(original)));
        _peer.ForgetRecovery(original, file, () => { });
        Assert.Empty(_store.RecoveryList(Recovery(_store, id)));
        Archive(id);
    }

    [Fact]
    public void FileRecoveryRequiresAPrivateDatabaseAcrossApproval()
    {
        if (OperatingSystem.IsWindows()) return;
        var scope = Recovery(_store, Chat());
        var initial = File.GetUnixFileMode(Database);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, initial);
        Assert.Throws<InvalidOperationException>(() => Keep(_store, scope, check: () =>
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Database, initial | UnixFileMode.GroupRead);
        }));
        Assert.Throws<InvalidOperationException>(() => _store.RecoveryList(scope));
        File.SetUnixFileMode(Database, initial);
        Assert.Empty(_store.RecoveryList(scope));
    }

    [Fact]
    public void FileRecoveryGuardsOwnershipChangesEvenThroughAnotherClient()
    {
        string id = Chat();
        _store.Create("Managed", apiManaged: true);
        var scope = Recovery(_store, id);
        var selected = Keep(_store, scope);
        foreach (string mutation in new[]
        {
            "INSERT INTO api_managed(session_id) VALUES($id)",
            "UPDATE api_managed SET session_id=$id",
            "UPDATE sessions SET profile='other' WHERE id=$id",
            "UPDATE sessions SET created=created+1 WHERE id=$id"
        })
        {
            var failure = Assert.Throws<SqliteException>(() => Sql(mutation, id));
            Assert.Contains("Forget retained file versions", failure.Message);
        }
        Assert.False(_peer.Get(id)!.ApiManaged);
        Assert.Equal(selected, Assert.Single(_store.RecoveryList(scope)));
        _store.ForgetRecovery(scope, selected, () => { });
        Sql("INSERT INTO api_managed(session_id) VALUES($id)", id);
        Assert.True(_store.Get(id)!.ApiManaged);
        Assert.Throws<InvalidOperationException>(() => Keep(_store, scope));
    }

    [Fact]
    public void FileRecoveryQuotaIsPerProfileAndRollsBackOnFailure()
    {
        string id = Chat(), other = Chat();
        var scope = Recovery(_store, id);
        var second = Recovery(_peer, other);
        Assert.Throws<ArgumentException>(() => Keep(_store, scope, new byte[SessionStore.RecoveryBytes + 1]));
        Assert.Throws<IOException>(() => Keep(_store, scope, check: () => throw new IOException()));
        Assert.Empty(_store.RecoveryList(scope));
        var first = Keep(_store, scope, new byte[SessionStore.RecoveryBytes]);
        for (int i = 1; i < SessionStore.RecoveryCount; i++) Keep(_peer, second);
        Assert.Throws<InvalidOperationException>(() => _store.RecoveryList(scope, requireCapacity: true));
        Assert.Throws<InvalidOperationException>(() => Keep(_peer, second));
        Assert.Throws<IOException>(() => _store.ForgetRecovery(scope, first, () => throw new IOException()));
        Assert.Equal(first, Assert.Single(_store.RecoveryList(scope)));
        _store.ForgetRecovery(scope, first, () => { });
        Keep(_peer, second);
        Assert.Equal(SessionStore.RecoveryCount, _peer.RecoveryList(second).Count);
    }

    [Fact]
    public void FileRecoveryRejectsCrossOwnerAndChangedBodyOrMetadataBeforePublication()
    {
        string id = Chat();
        var scope = Recovery(_store, id);
        var file = Keep(_store, scope);
        var changed = scope with { HomeIdentity = new string('c', 64) };
        Assert.Throws<InvalidOperationException>(() => _store.RecoveryList(changed));
        Assert.Throws<InvalidOperationException>(() => _store.RecoveryBody(Recovery(_store, Chat()), file));
        Sql("UPDATE file_recovery SET body=zeroblob(length(body)) WHERE id=$id", file.Id);
        Assert.Throws<InvalidOperationException>(() => _store.RecoveryBody(scope, file));
        Assert.Throws<InvalidOperationException>(() => _store.PublishRecovery(scope, file, () => Assert.Fail("published")));
        Sql("UPDATE file_recovery SET path='swapped.md' WHERE id=$id", file.Id);
        Assert.Throws<InvalidOperationException>(() => _store.RecoveryList(scope));
        Assert.Throws<InvalidOperationException>(() => _store.ForgetRecovery(scope, file, () => Assert.Fail("removed")));
    }

    [Fact]
    public void FileRecoveryRechecksDeletionAndQueuedWorkAtCommit()
    {
        var scope = Recovery(_store, Chat());
        _peer.Delete(scope.Selected.Id);
        Assert.Throws<InvalidOperationException>(() => Keep(_store, scope));

        string automatic = Chat();
        var goal = _peer.SetGoal(automatic, "another turn", 2);
        scope = Recovery(_store, automatic);
        var run = _peer.BeginGoalRun(automatic, goal.Revision);
        Assert.Throws<InvalidOperationException>(() => Keep(_store, scope));
        _peer.StopGoalRun(run, "done");

        scope = Recovery(_store, Chat());
        var file = Keep(_store, scope);
        _peer.EnqueueInput(scope.Selected.Id, "delayed turn", []);
        Assert.Throws<InvalidOperationException>(() => _store.PublishRecovery(scope, file, () => Assert.Fail("published")));
        Assert.Throws<InvalidOperationException>(() => _store.ForgetRecovery(scope, file, () => Assert.Fail("removed")));
        Assert.Throws<InvalidOperationException>(() => Keep(_store, scope));
    }

    [Fact]
    public async Task FileRecoveryPublicationAndCompetingForgetAreSerialized()
    {
        string id = Chat();
        var scope = Recovery(_store, id);
        var peer = Recovery(_peer, id);
        var file = Keep(_store, scope);
        using var start = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        var forget = Task.Run(() =>
        {
            start.Wait(Token);
            entered.Set();
            _peer.ForgetRecovery(peer, file, () => { });
            _peer.Delete(id);
        }, Token);
        try
        {
            _store.PublishRecovery(scope, file, () =>
            {
                start.Set();
                Assert.True(entered.Wait(TimeSpan.FromSeconds(10), Token));
                Assert.False(forget.IsCompleted);
            });
        }
        finally { start.Set(); }
        await forget.WaitAsync(TimeSpan.FromSeconds(15), Token);
        Assert.Null(_store.Get(id));
        Assert.Throws<InvalidOperationException>(() => _store.PublishRecovery(scope, file, () => Assert.Fail("replayed")));
    }
}
