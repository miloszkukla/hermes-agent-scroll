using System.Text;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed partial class SideJobTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesSideJobs-");
    private readonly SessionStore _store;
    private readonly string _id;
    private string Database => Path.Combine(_root.FullName, "conversations.db");
    private const string Workspace = "/example";
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Model = "vendor/Model-4:free";

    public SideJobTests()
    {
        _store = new SessionStore(Database);
        _id = _store.CreateBound("New chat", Workspace, "parent", new("bound", "https://example.test")).Id;
    }

    public void Dispose()
    {
        _store.Dispose();
        _root.Delete(true);
    }

    private object? Execute(string sql)
    {
        using var db = new SqliteConnection($"Data Source={Database};Pooling=False");
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = sql;
        return query.ExecuteScalar();
    }

    private void AssertAbsent(params string[] markers)
    {
        foreach (var file in new[] { Database, Database + "-wal" }.Where(File.Exists))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            string raw = Encoding.UTF8.GetString(buffer.ToArray());
            foreach (string marker in markers) Assert.DoesNotContain(marker, raw);
        }
    }

    private SideJobLease Start(SessionStore? owner = null)
    {
        owner ??= _store;
        var (session, route) = owner.ReadSideDestination(_id);
        return owner.StartSideJob(session, route, SideJobKind.Background, Model);
    }

    private static SideJobLease Review(SessionStore owner, SideQuestionSnapshot snapshot) =>
        owner.StartSideJob(snapshot.Session, snapshot.Route, SideJobKind.Review, Model, snapshot);

    [Fact]
    public void IndependentJobBillsTheExactModelWithoutAppendingOrChangingTheChat()
    {
        _store.SaveDraft(_id, "hold");
        var queued = _store.EnqueueInput(_id, "later", []);
        var (original, route) = _store.Destination(_id);
        Assert.Empty(_store.ReadSideDestination(_id).Session.Draft);
        var lease = Start();
        var initial = lease.Receipt;
        Assert.Equal(SideJobKind.Background, initial.Kind);
        Assert.Equal(SideJobStatus.Running, initial.Status);
        Assert.Equal(Model, initial.Model);
        Assert.True(Guid.TryParseExact(initial.Id, "N", out _));
        Assert.Equal(initial, Assert.Single(_store.SideJobs(_id)));
        Assert.True(_store.TryAddSideJobUsage(lease, new(13, 2, 4)));
        Assert.True(_store.TryAddSideJobUsage(lease, new(5, 1)));
        Assert.Equal(new TokenUsage(18, 3, 4), lease.Receipt.Usage);
        Assert.Equal(2, lease.Receipt.Requests);
        Assert.Equal(lease.Receipt, _store.SideJob(_id, lease.Id));
        Assert.True(_store.FinishSideJob(lease, SideJobStatus.Completed, "answer"));
        Assert.Equal(SideJobStatus.Completed, lease.Receipt.Status);
        Assert.Equal("answer", lease.Receipt.Summary);
        Assert.NotNull(lease.Receipt.FinishedAt);
        Assert.False(_store.TryAddSideJobUsage(lease, new(1, 1)));
        using var reopened = new SessionStore(Database);
        Assert.Equal(lease.Receipt, reopened.SideJob(_id, lease.Id));
        Assert.Equal((original with { InputTokens = 18, OutputTokens = 3 }, route), reopened.Destination(_id));
        Assert.Empty(reopened.Messages(_id));
        Assert.Equal(queued.Id, Assert.Single(reopened.QueuedInputs(_id)).Id);
        var usage = reopened.Usage();
        Assert.Equal(lease.Receipt.Usage, usage.Totals);
        Assert.Equal(2, usage.Requests);
        Assert.Equal(new ModelUsage(Model, usage.Totals, 2), Assert.Single(usage.Models));
        Assert.Equal(usage.Totals, Assert.Single(usage.Sessions).Totals);
    }

    [Fact]
    public void ReviewBindsTheExactOwnerAndApprovedTextWhileTheForegroundKeepsAppending()
    {
        using var peer = new SessionStore(Database);
        var missing = _store.ReadSideQuestion(_id, token: Token);
        Assert.Throws<InvalidOperationException>(() => Review(_store, missing));
        _store.Append(_id, new("user", "question"));
        var snapshot = _store.ReadSideQuestion(_id, token: Token);
        Assert.Throws<ArgumentException>(() => _store.StartSideJob(snapshot.Session, snapshot.Route, SideJobKind.Review, Model));
        Assert.Throws<ArgumentException>(() => _store.StartSideJob(snapshot.Session, snapshot.Route, SideJobKind.Background, Model, snapshot));
        Assert.Throws<InvalidOperationException>(() => Review(peer, snapshot));
        peer.Append(_id, new("assistant", "a later answer"));
        var job = Review(_store, snapshot);
        Assert.Equal(SideJobKind.Review, job.Receipt.Kind);
        Assert.Throws<InvalidOperationException>(() => Review(_store, snapshot));
        Assert.False(_store.TryAddSideUsage(snapshot, Model, 10, 4, 0));
        Assert.Equal("question", Assert.Single(snapshot.Messages).Content);
        Assert.True(_store.FinishSideJob(job, SideJobStatus.Completed, "review"));
        Assert.Equal(["question", "a later answer"], peer.Messages(_id).Select(m => m.Content));
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("model")]
    [InlineData("workspace")]
    [InlineData("route")]
    [InlineData("archive")]
    public void AStaleReviewNeverStarts(string change)
    {
        _store.Append(_id, new("user", "approved"));
        var snapshot = _store.ReadSideQuestion(_id, token: Token);
        switch (change)
        {
            case "edit": Execute("UPDATE messages SET content='replaced'"); break;
            case "model": _store.SetModel(_id, "changed"); break;
            case "workspace": _store.SetWorkspace(_id, null); break;
            case "route": _store.ChangeDestination(_id, snapshot.Route, "parent", 1, new("other", "origin"), "parent"); break;
            case "archive": _store.Archive(_id, true); break;
        }
        Assert.Throws<InvalidOperationException>(() => Review(_store, snapshot));
        Assert.Empty(_store.SideJobs(_id));
    }

    [Fact]
    public void TwoIndependentOwnersSurviveEachOthersRecoveryAndOnlyTheExactLeaseCanFinish()
    {
        using var peer = new SessionStore(Database);
        using var survivor = new SessionStore(Database);
        var mine = Start();
        var theirs = Start(peer);
        Assert.Equal([theirs.Receipt, mine.Receipt], survivor.SideJobs(_id));
        Assert.Throws<InvalidOperationException>(() => Start(survivor));
        Assert.False(peer.RequestSideJobStop(mine));
        Assert.False(peer.FinishSideJob(mine, SideJobStatus.Completed, "foreign"));
        Assert.False(_store.TryAddSideJobUsage(theirs, new(8, 1)));
        var forged = new SideJobLease(_store, mine.Receipt, false);
        Assert.False(_store.RequestSideJobStop(forged));
        Assert.False(_store.TryAddSideJobUsage(forged, new(1, 1)));
        Assert.False(_store.FinishSideJob(forged, SideJobStatus.Failed));
        Assert.True(peer.TryAddSideJobUsage(theirs, new(7, 2, 3)));
        Assert.True(peer.RequestSideJobStop(theirs));
        peer.Dispose();
        var interrupted = survivor.SideJob(_id, theirs.Id)!;
        Assert.Equal(SideJobStatus.Interrupted, interrupted.Status);
        Assert.Equal(new TokenUsage(7, 2, 3), interrupted.Usage);
        Assert.NotNull(interrupted.FinishedAt);
        Assert.Equal(1L, Execute("SELECT count(*) FROM side_jobs WHERE status=5 AND owner IS NULL AND ticket IS NULL"));
        Assert.Equal(mine.Receipt, survivor.SideJob(_id, mine.Id));
        Assert.False(survivor.FinishSideJob(theirs, SideJobStatus.Completed, "late"));
        Assert.True(_store.FinishSideJob(mine, SideJobStatus.Completed, "mine"));
        Assert.Equal("mine", survivor.SideJob(_id, mine.Id)!.Summary);
        Assert.Empty(survivor.Messages(_id));
    }

    [Fact]
    public async Task AdmissionCountsIndependentConcurrentOwnersInOneWriterTransaction()
    {
        using var peer = new SessionStore(Database);
        using var other = new SessionStore(Database);
        SessionStore[] owners = [_store, peer, other];
        var jobs = await Task.WhenAll(owners.Select(store => Task.Run(() =>
        {
            try { return Start(store); }
            catch (InvalidOperationException) { return null; }
        }, Token)));
        var accepted = jobs.OfType<SideJobLease>().ToArray();
        Assert.Equal(2, accepted.Length);
        Assert.Equal(2, _store.SideJobs(_id).Count);
        foreach (var job in accepted)
        {
            Assert.Equal(job.Receipt, other.SideJob(_id, job.Id));
            Assert.True(owners[Array.IndexOf(jobs, job)].FinishSideJob(job, SideJobStatus.Completed, "result"));
        }
        Assert.All(peer.SideJobs(_id), item => Assert.Equal(SideJobStatus.Completed, item.Status));
    }

    [Fact]
    public void CheckingForLiveJobsRequiresBothTheOriginalStoreAndTheExactTicket()
    {
        using var peer = new SessionStore(Database);
        using var task = Start();
        using var forged = new SideJobLease(_store, task.Receipt, false);
        Assert.True(_store.IsSideJobActive(task));
        Assert.False(peer.IsSideJobActive(task));
        Assert.False(_store.IsSideJobActive(forged));
        Assert.True(_store.RequestSideJobStop(task));
        Assert.False(_store.IsSideJobActive(task));
        Assert.True(_store.FinishSideJob(task, SideJobStatus.Cancelled));
        Assert.False(_store.IsSideJobActive(task));
        using var active = Start();
        _store.Dispose();
        Assert.False(_store.IsSideJobActive(active));
        Assert.Equal(SideJobStatus.Interrupted, peer.SideJob(_id, active.Id)!.Status);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void PeerArchivePermanentlyStopsTheTaskEvenAcrossAnImmediateRestore(bool restore, bool api)
    {
        using var peer = new SessionStore(Database);
        string id = api ? _store.Create(workspace: Workspace, apiManaged: true).Id : _id;
        using var task = api ? Api(_store, id, Nonce()) : Start();
        Assert.True(_store.IsSideJobActive(task));
        peer.Archive(id, true);
        if (restore) peer.Archive(id, false);
        Assert.False(_store.IsSideJobActive(task));
        Assert.False(_store.RequestSideJobStop(task));
        if (!api) Assert.Equal(SideJobStatus.Stopping, peer.SideJob(id, task.Id)!.Status);
        Assert.True(_store.TryAddSideJobUsage(task, new(12, 3)));
        Assert.Equal(SideJobStatus.Stopping, task.Receipt.Status);
        Assert.True(_store.FinishSideJob(task, SideJobStatus.Completed, "discarded-after-archive"));
        Assert.Equal(SideJobStatus.Cancelled, task.Receipt.Status);
        Assert.Null(task.Receipt.Summary);
        Assert.Equal(new TokenUsage(12, 3), peer.Usage().Totals);
        AssertAbsent("discarded-after-archive");
    }

    [Fact]
    public void ArchiveDuringRedactionCannotPublishAnAnswer()
    {
        using var task = Start();
        IEnumerable<string> DuringScan()
        {
            using var peer = new SessionStore(Database);
            peer.Archive(_id, true);
            peer.Archive(_id, false);
            yield return "unrelated";
        }
        Assert.True(_store.FinishSideJob(task, SideJobStatus.Completed, "discard-this", DuringScan()));
        Assert.Equal(SideJobStatus.Cancelled, task.Receipt.Status);
        Assert.Null(task.Receipt.Summary);
        AssertAbsent("discard-this");
    }

    [Fact]
    public void DeletingTheChatRevokesAdmissionAndRejectsLateCompletions()
    {
        using var peer = new SessionStore(Database);
        using var task = Start();
        peer.Delete(_id);
        Assert.False(_store.IsSideJobActive(task));
        Assert.False(_store.RequestSideJobStop(task));
        Assert.False(_store.TryAddSideJobUsage(task, new(5, 6)));
        Assert.False(_store.FinishSideJob(task, SideJobStatus.Completed, "must-never-return"));
        Assert.Null(_store.SideJob(_id, task.Id));
        Assert.Equal(0, _store.Usage().Requests);
        AssertAbsent("must-never-return");
    }

    [Fact]
    public void ReleasingOneTaskAfterADiskErrorDoesNotInterruptItsLiveSibling()
    {
        using var peer = new SessionStore(Database);
        var active = Start();
        var abandoned = Start();
        Execute("""
            CREATE TRIGGER reject_result BEFORE UPDATE OF status ON side_jobs WHEN new.finished IS NOT NULL
            BEGIN SELECT RAISE(ABORT,'finish'); END;
            """);
        Assert.Throws<SqliteException>(() => _store.FinishSideJob(abandoned, SideJobStatus.Completed, "dropped"));
        abandoned.Dispose();
        abandoned.Dispose();
        Execute("DROP TRIGGER reject_result");
        Assert.False(_store.FinishSideJob(abandoned, SideJobStatus.Completed, "too late"));
        Assert.Equal(SideJobStatus.Interrupted, peer.SideJob(_id, abandoned.Id)!.Status);
        Assert.Equal(active.Receipt, peer.SideJob(_id, active.Id));
        Assert.True(_store.FinishSideJob(active, SideJobStatus.Completed, "kept"));
        Assert.Equal("kept", peer.SideJob(_id, active.Id)!.Summary);
    }

    [Fact]
    public void RestartHealsOnlyAbandonedWorkWithoutResubmittingIt()
    {
        var job = Start();
        _store.Dispose();
        using var reopened = new SessionStore(Database);
        var dead = Assert.Single(reopened.SideJobs(_id));
        Assert.Equal(job.Id, dead.Id);
        Assert.Equal(SideJobStatus.Interrupted, dead.Status);
        Assert.NotNull(dead.FinishedAt);
        Assert.Null(dead.Summary);
        using var second = new SessionStore(Database);
        Assert.Equal(dead, Assert.Single(second.SideJobs(_id)));
        Assert.Empty(second.Messages(_id));
        Assert.Empty(second.QueuedInputs(_id));
        Assert.Equal(0, second.Usage().Requests);
        var fresh = Start(second);
        Assert.NotEqual(job.Id, fresh.Id);
        Assert.Equal([fresh.Receipt, dead], reopened.SideJobs(_id));
    }

    [Fact]
    public void CancellationDuringRedactionWinsAndLateUsageDoesNotResurrectTheTask()
    {
        var job = Start();
        IEnumerable<string> DuringScan()
        {
            Assert.True(_store.RequestSideJobStop(job));
            Assert.Equal(SideJobStatus.Stopping, job.Receipt.Status);
            Assert.False(_store.RequestSideJobStop(job));
            Assert.True(_store.TryAddSideJobUsage(job, new(123, 10)));
            yield return "unrelated";
        }
        Assert.True(_store.FinishSideJob(job, SideJobStatus.Completed, "discarded-result", DuringScan()));
        Assert.Equal(SideJobStatus.Cancelled, job.Receipt.Status);
        Assert.Null(job.Receipt.Summary);
        Assert.False(_store.FinishSideJob(job, SideJobStatus.Completed, "late-result"));
        Assert.False(_store.TryAddSideJobUsage(job, new(8, 4)));
        Assert.False(_store.RequestSideJobStop(job));
        Assert.Equal(job.Receipt, _store.SideJob(_id, job.Id));
        Assert.Equal(new TokenUsage(123, 10), _store.Usage().Totals);
        AssertAbsent("discarded-result", "late-result");
    }

    [Fact]
    public async Task CompetingUsageAndCompletionEachHaveOneAtomicCommit()
    {
        var job = Start();
        var token = TestContext.Current.CancellationToken;
        var charges = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => _store.TryAddSideJobUsage(job, new(2, 1, 1)), token)));
        Assert.All(charges, Assert.True);
        Assert.Equal(new TokenUsage(16, 8, 8), job.Receipt.Usage);
        var attempts = await Task.WhenAll(Enumerable.Range(0, 12).Select(i =>
            Task.Run(() => _store.FinishSideJob(job, SideJobStatus.Completed, "result " + i), token)));
        Assert.Single(attempts, value => value);
        Assert.Equal("result " + Array.IndexOf(attempts, true), job.Receipt.Summary);
        Assert.Equal(job.Receipt, _store.SideJob(_id, job.Id));
        Assert.Equal(job.Receipt.Usage, _store.Usage().Totals);
        Assert.Equal(8, _store.Usage().Requests);
    }

    [Fact]
    public void UsageAndCompletionRollBackTogetherWithTheirPublishedReceipts()
    {
        var job = Start();
        var initial = job.Receipt;
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.TryAddSideJobUsage(job, new(-1, 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.FinishSideJob(job, SideJobStatus.Stopping));
        Execute("""
            CREATE TRIGGER reject_charge BEFORE INSERT ON usage_by_day
            BEGIN SELECT RAISE(ABORT,'usage'); END;
            CREATE TRIGGER reject_result BEFORE UPDATE OF status ON side_jobs WHEN new.finished IS NOT NULL
            BEGIN SELECT RAISE(ABORT,'finish'); END;
            """);
        Assert.Throws<SqliteException>(() => _store.TryAddSideJobUsage(job, new(42, 3)));
        Assert.Throws<SqliteException>(() => _store.FinishSideJob(job, SideJobStatus.Completed, "answer"));
        Assert.Equal(initial, job.Receipt);
        Assert.Equal(initial, _store.SideJob(_id, job.Id));
        Assert.Equal(0, _store.Get(_id)!.InputTokens);
        Assert.Equal(0, _store.Usage().Requests);
        Execute("DROP TRIGGER reject_result; DROP TRIGGER reject_charge");
        Assert.True(_store.TryAddSideJobUsage(job, new(2, 3)));
        Assert.True(_store.FinishSideJob(job, SideJobStatus.Completed, "done"));
        Assert.Equal(job.Receipt, _store.SideJob(_id, job.Id));
    }
}
