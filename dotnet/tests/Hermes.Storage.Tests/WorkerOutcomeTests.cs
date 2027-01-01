using System.Text;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed partial class WorkerOutcomeTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesWorkers-");
    private string Database => Path.Combine(_root.FullName, "conversations.db");
    private const string Workspace = "/synthetic";
    public void Dispose() => _root.Delete(true);

    private static string Chat(SessionStore store, bool apiManaged = false)
    {
        string id = store.Create("Chat", Workspace, apiManaged: apiManaged).Id;
        store.Append(id, new("user", "Parent prompt"));
        return id;
    }

    private object? Execute(string sql)
    {
        using var db = new SqliteConnection($"Data Source={Database};Pooling=False");
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = sql;
        return query.ExecuteScalar();
    }

    [Fact]
    public void AWholeBatchIsRegisteredBeforeUseWithoutChangingTheParentOrItsUsage()
    {
        using var store = new SessionStore(Database);
        string id = Chat(store);
        var parent = store.Get(id);
        var batch = store.StartWorkers(id, 3, background: true);
        Assert.Equal([1, 2, 3], batch.Select(item => item.Number));
        Assert.Single(batch.Select(item => item.BatchId).Distinct());
        Assert.Equal(3, batch.Select(item => item.Id).Distinct().Count());
        Assert.All(batch, item =>
        {
            Assert.True(Guid.TryParseExact(item.Id, "N", out _));
            Assert.True(Guid.TryParseExact(item.BatchId, "N", out _));
            Assert.Equal(id, item.SessionId);
            Assert.True(item.Background);
            Assert.Equal(WorkerStatus.Running, item.Status);
            Assert.Null(item.Summary);
            Assert.Null(item.FinishedAt);
            Assert.Equal(item, store.Worker(id, item.Id));
        });
        Assert.Equal(batch, store.Workers(id));
        Assert.True(store.FinishWorker(id, batch[2].Id, WorkerStatus.Completed, "Useful answer"));
        Assert.True(store.FinishWorker(id, batch[0].Id, WorkerStatus.Cancelled));
        Assert.True(store.FinishWorker(id, batch[1].Id, WorkerStatus.Failed));
        Assert.False(store.FinishWorker(id, batch[2].Id, WorkerStatus.Failed));
        using var reopened = new SessionStore(Database);
        var reports = reopened.Workers(id);
        Assert.Equal([WorkerStatus.Cancelled, WorkerStatus.Failed, WorkerStatus.Completed], reports.Select(item => item.Status));
        Assert.All(reports, item => Assert.NotNull(item.FinishedAt));
        Assert.Equal("Useful answer", reports[^1].Summary);
        Assert.DoesNotContain("Useful answer", reports[^1].ToString());
        Assert.Equal(parent, store.Get(id));
        Assert.Single(store.Messages(id));
        Assert.Equal(0, Assert.Single(store.Usage().Sessions).Requests);
        Assert.Empty(store.QueuedInputs(id));
    }

    [Fact]
    public void InvalidOrPartialAdmissionNeverLeavesUntrackedChildren()
    {
        using var store = new SessionStore(Database);
        var id = store.Create().Id;
        store.Append(id, new("system", "system only"));
        Assert.Throws<InvalidOperationException>(() => store.StartWorkers(id, 1));
        store.Append(id, new("user", "saved"));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.StartWorkers(id, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.StartWorkers(id, 9));
        store.Archive(id, true);
        Assert.Throws<KeyNotFoundException>(() => store.StartWorkers(id, 1));
        store.Archive(id, false);
        Execute("""
            CREATE TRIGGER reject_second BEFORE INSERT ON worker_outcomes WHEN new.number=2
            BEGIN SELECT RAISE(ABORT,'synthetic'); END
            """);
        Assert.Throws<SqliteException>(() => store.StartWorkers(id, 3));
        Assert.Empty(store.Workers(id));
        Execute("DROP TRIGGER reject_second");
        var active = store.StartWorkers(id, 8);
        Assert.Throws<InvalidOperationException>(() => store.StartWorkers(id, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.FinishWorker(id, active[0].Id, WorkerStatus.Running));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.FinishWorker(id, active[0].Id, (WorkerStatus)999));
        Assert.Equal(active, store.Workers(id));
    }

    [Fact]
    public void LivePeersCannotBeInterruptedOrCompletedByASecondHandle()
    {
        using var owner = new SessionStore(Database);
        using var peer = new SessionStore(Database);
        using var stranger = new SessionStore(Database, "stranger");
        string id = Chat(owner), other = Chat(owner);
        var worker = Assert.Single(owner.StartWorkers(id, 1));
        Assert.Empty(stranger.Workers(id));
        Assert.Null(stranger.Worker(id, worker.Id));
        Assert.Throws<KeyNotFoundException>(() => stranger.StartWorkers(id, 1));
        Assert.False(stranger.FinishWorker(id, worker.Id, WorkerStatus.Cancelled));
        Assert.Equal(0, stranger.InterruptWorkers(id));
        Assert.Null(owner.Worker(id, null!));
        Assert.Null(owner.Worker(id, worker.Id[..10]));
        Assert.Null(owner.Worker(other, worker.Id));
        Assert.False(owner.FinishWorker(other, worker.Id, WorkerStatus.Cancelled));
        Assert.Equal(0, peer.InterruptWorkers(id));
        Assert.False(peer.FinishWorker(id, worker.Id, WorkerStatus.Completed, "peer"));
        Assert.Throws<InvalidOperationException>(() => peer.StartWorkers(id, 1));
        Assert.Equal(worker, Assert.Single(peer.Workers(id)));
        Assert.True(owner.FinishWorker(id, worker.Id, WorkerStatus.Completed, "owned"));
        Assert.Equal("owned", peer.Worker(id, worker.Id)!.Summary);
        Assert.Single(peer.StartWorkers(id, 1));
    }

    [Fact]
    public void CrashProjectionIsReadOnlyAndNeverRestartsAbandonedWork()
    {
        using var replacement = new SessionStore(Database);
        string id = Chat(replacement);
        IReadOnlyList<WorkerOutcome> batch;
        using (var owner = new SessionStore(Database))
        {
            batch = owner.StartWorkers(id, 3);
            Assert.True(owner.FinishWorker(id, batch[0].Id, WorkerStatus.Completed, "done"));
        }
        var marker = replacement.ChangeMarker();
        Assert.Equal(WorkerStatus.Completed, replacement.Worker(id, batch[0].Id)!.Status);
        Assert.All(replacement.Workers(id).Where(item => item.Id != batch[0].Id), item =>
        {
            Assert.Equal(WorkerStatus.Interrupted, item.Status);
            Assert.Null(item.FinishedAt);
        });
        Assert.Equal(marker, replacement.ChangeMarker());
        Assert.False(replacement.FinishWorker(id, batch[1].Id, WorkerStatus.Completed, "revived"));
        Assert.Single(replacement.Messages(id));
        Assert.Empty(replacement.QueuedInputs(id));

        var fresh = Assert.Single(replacement.StartWorkers(id, 1));
        Assert.NotEqual(batch[0].BatchId, fresh.BatchId);
        Assert.NotNull(replacement.Worker(id, batch[1].Id)!.FinishedAt);
        Assert.Equal(WorkerStatus.Interrupted, replacement.Worker(id, batch[2].Id)!.Status);
        Assert.Equal(fresh, Assert.Single(replacement.Workers(id), item => item.Status == WorkerStatus.Running));
    }

    [Fact]
    public async Task OnlyOneOwnerCanRegisterAndEachWorkerCanFinishOnlyOnce()
    {
        using var owner = new SessionStore(Database);
        using var peer = new SessionStore(Database);
        string id = Chat(owner);
        var token = TestContext.Current.CancellationToken;
        Task<WorkerOutcome?> Start(SessionStore store) => Task.Run<WorkerOutcome?>(() =>
        {
            try { return store.StartWorkers(id, 1).Single(); }
            catch (InvalidOperationException) { return null; }
        }, token);
        var starts = await Task.WhenAll(Start(owner), Start(peer));
        var active = Assert.Single(starts.OfType<WorkerOutcome>());
        var winner = starts[0] == null ? peer : owner;
        var finished = await Task.WhenAll(Enumerable.Range(1, 12).Select(i =>
            Task.Run(() => winner.FinishWorker(id, active.Id, WorkerStatus.Completed, "result " + i), token)));
        Assert.Single(finished, accepted => accepted);
        Assert.Equal("result " + (Array.IndexOf(finished, true) + 1), Assert.Single(peer.Workers(id)).Summary);
    }

    [Fact]
    public void RetentionNeverPrunesARunningWorkerOrAnotherParent()
    {
        using var store = new SessionStore(Database);
        string id = Chat(store), other = Chat(store);
        var held = Assert.Single(store.StartWorkers(id, 1));
        var sibling = Assert.Single(store.StartWorkers(other, 1));
        Assert.True(store.FinishWorker(other, sibling.Id, WorkerStatus.Completed, "sibling result"));
        var past = new List<string>();
        for (int batch = 0; batch < 8; batch++)
        {
            foreach (var item in store.StartWorkers(id, 7))
            {
                past.Add(item.Id);
                Assert.True(store.FinishWorker(id, item.Id, WorkerStatus.Completed, "ok"));
            }
        }
        var rows = store.Workers(id);
        Assert.Equal(51, rows.Count);
        Assert.Equal(held, rows[0]);
        Assert.Null(store.Worker(id, past[0]));
        Assert.NotNull(store.Worker(id, past[^1]));
        Assert.True(store.FinishWorker(id, held.Id, WorkerStatus.Completed, "late report"));
        Assert.Equal(50, store.Workers(id).Count);
        Assert.Equal("late report", store.Worker(id, held.Id)!.Summary);
        Assert.Equal("sibling result", Assert.Single(store.Workers(other)).Summary);
    }

    [Theory]
    [InlineData(WorkerStatus.Failed)]
    [InlineData(WorkerStatus.Cancelled)]
    [InlineData(WorkerStatus.Interrupted)]
    [InlineData(WorkerStatus.Incomplete)]
    public void UnsuccessfulWorkersDoNotStoreErrorsOrPartialOutput(WorkerStatus status)
    {
        using var store = new SessionStore(Database);
        string id = Chat(store);
        var item = Assert.Single(store.StartWorkers(id, 1));
        Assert.True(store.FinishWorker(id, item.Id, status, "synthetic-private-exception"));
        Assert.Equal(status, store.Worker(id, item.Id)!.Status);
        Assert.Null(store.Worker(id, item.Id)!.Summary);
        AssertAbsent("synthetic-private-exception");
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

    [Fact]
    public void SuccessfulOutputIsScrubbedBeforeItEverEntersTheWal()
    {
        using var store = new SessionStore(Database);
        string id = Chat(store);
        var batch = store.StartWorkers(id, 3);
        const string goal = "private goal echo", context = "sensitive background", token = "opaque-fixture-marker";
        const string path = "/home/fixture/not-public", windows = @"C:\fixture\private-file";
        string text = $"Findings: {goal}, {context}, {token}, token=synthetic-password {path} {windows}\r\nsafe\u0000\u202e";
        Assert.True(store.FinishWorker(id, batch[0].Id, WorkerStatus.Completed, text, [goal, context, token]));
        string output = store.Worker(id, batch[0].Id)!.Summary!;
        Assert.Contains("Findings", output);
        Assert.EndsWith("\nsafe", output);
        Assert.True(store.FinishWorker(id, batch[1].Id, WorkerStatus.Completed, new string('z', 7994) + token, [token]));
        Assert.EndsWith("***", store.Worker(id, batch[1].Id)!.Summary);
        Assert.True(store.FinishWorker(id, batch[2].Id, WorkerStatus.Completed, new string('X', 262145) + token));
        Assert.Null(store.Worker(id, batch[2].Id)!.Summary);
        AssertAbsent(goal, context, token, "synthetic-password", path, windows);
    }

    [Fact]
    public void UnicodeCapsCountScalarsAndNeverSplitACharacter()
    {
        using var store = new SessionStore(Database);
        string id = Chat(store);
        var item = Assert.Single(store.StartWorkers(id, 1));
        string all = string.Concat(Enumerable.Repeat("🧪", 8000));
        Assert.True(store.FinishWorker(id, item.Id, WorkerStatus.Completed, all + "x"));
        Assert.Equal(all, store.Worker(id, item.Id)!.Summary);
    }

    [Fact]
    public void PrivateReportsStayOutsideReplayBranchRewindAndExports()
    {
        using var store = new SessionStore(Database);
        string id = Chat(store);
        store.AppendBatch(id, [new("assistant", "first"), new("user", "second")]);
        var selected = store.SelectPrompt(id, -1, TestContext.Current.CancellationToken);
        var item = Assert.Single(store.StartWorkers(id, 1));
        const string marker = "isolated-result-not-for-replay";
        Assert.True(store.FinishWorker(id, item.Id, WorkerStatus.Completed, marker));
        Assert.DoesNotContain(marker, store.ExportJson(id));
        Assert.DoesNotContain(marker, store.ExportMarkdown(id));
        Assert.DoesNotContain(item.Id, store.ExportJson(id));
        Assert.Empty(store.Search(marker));
        Assert.Empty(store.FindMessages(id, marker, token: TestContext.Current.CancellationToken));
        Assert.Equal(3, store.Observe(id)!.Messages.Count);
        Assert.Equal(3, store.ActiveMessages(id).Count);
        Assert.Empty(store.Workers(store.Branch(id).Id));
        Assert.Empty(store.Workers(store.BranchBefore(selected).Id));
        Assert.Empty(store.Workers(store.ImportJson(store.ExportJson(id)).Id));
        store.Compact(id, selected.Message.Sequence, new("user", "summary"));
        Assert.Equal(marker, store.Worker(id, item.Id)!.Summary);
        store.Delete(id);
        Assert.Empty(store.Workers(id));
        Assert.Equal(0L, Execute("SELECT count(*) FROM worker_outcomes"));
    }
}
