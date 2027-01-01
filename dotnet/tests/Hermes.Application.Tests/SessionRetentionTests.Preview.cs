namespace Hermes.Application.Tests;

public sealed partial class SessionRetentionTests
{
    private void AssertNoPolicy()
    {
        using var db = Open(_profile.SessionsPath);
        using var command = db.CreateCommand();
        command.CommandText = "SELECT policy FROM retention_policies";
        Assert.Null(command.ExecuteScalar());
    }

    private string PendingSidecar()
    {
        string path = Path.Join(_profile.Home, "routines.db");
        Assert.True(File.Exists(path));
        Sql("PRAGMA wal_checkpoint(TRUNCATE)", database: path);
        Assert.False(File.Exists(path + "-wal"));
        File.WriteAllBytes(path + "-shm", []);
        return path + "-shm";
    }

    [Fact]
    public void FreshReviewRecoversAfterTheRoutinePollerRemovesItsLastSidecar()
    {
        var path = PendingSidecar();
        int retries = 0;
        var observed = RetentionOwners.Preview(_profile.Home, null, () =>
        {
            retries++;
            File.Delete(path);
        }, Token);
        Assert.Equal(1, retries);
        Assert.True(RetentionOwners.Valid(observed));
        AssertNoPolicy();
        Assert.False(Policy.Status(Token).Enabled);
        Assert.Equal(observed, RetentionOwners.Preview(_profile.Home, observed, () => Assert.Fail("Unexpected retry"), Token));
        Assert.True(Apply("on").Enabled);
    }

    [Theory]
    [InlineData("replace")]
    [InlineData("new")]
    [InlineData("disappear")]
    public void FreshReviewNeverAdoptsAChangedOwnerAcrossAttempts(string change)
    {
        if (change != "new") Assert.Empty(_host.Board.List());
        var path = PendingSidecar();
        int retries = 0;
        Assert.ThrowsAny<IOException>(() => RetentionOwners.Preview(_profile.Home, null, () =>
        {
            retries++;
            File.Delete(path);
            if (change == "new") Assert.Empty(_host.Board.List());
            else
            {
                string ledger = _host.Board.DatabasePath;
                File.Move(ledger, ledger + ".old");
                if (change == "replace") File.Copy(ledger + ".old", ledger);
            }
        }, Token));
        Assert.Equal(1, retries);
        AssertNoPolicy();
    }

    [Fact]
    public void PersistentSidecarAndCancellationAreBounded()
    {
        PendingSidecar();
        int retries = 0;
        Assert.ThrowsAny<IOException>(() => RetentionOwners.Preview(_profile.Home, null, () => retries++, Token));
        Assert.InRange(retries, 1, 2);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Assert.ThrowsAny<OperationCanceledException>(() =>
            RetentionOwners.Preview(_profile.Home, null, cancelled.Cancel, cancelled.Token));
        AssertNoPolicy();
    }

    [Fact]
    public void RollbackJournalDoesNotRetryEvenWhenSharedMemoryIsPresent()
    {
        PendingSidecar();
        File.WriteAllBytes(Path.Join(_profile.Home, "routines.db-journal"), []);
        int retries = 0;
        Assert.Throws<InvalidDataException>(() => RetentionOwners.Preview(_profile.Home, null, () => retries++, Token));
        Assert.Equal(0, retries);
        AssertNoPolicy();
    }

    [Fact]
    public void AnAlreadyReviewedDecisionIsNeverReopenedWhenSidecarsChange()
    {
        var review = Policy.Review("on", Token);
        string path = PendingSidecar();
        Assert.Throws<InvalidOperationException>(() => Policy.Apply(review, Token));
        File.Delete(path);
        Assert.Throws<InvalidOperationException>(() => Policy.Apply(review, Token));
        AssertNoPolicy();
        Assert.False(Policy.Status(Token).Enabled);
    }
}
