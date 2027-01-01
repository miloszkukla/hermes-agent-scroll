using System.Text;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed partial class SideJobTests
{
    [Fact]
    public void SuccessfulFindingsAreBoundedAndRedactedBeforeReachingTheWal()
    {
        const string goal = "synthetic job prompt";
        const string token = "opaque-fixture-marker";
        const string path = "/home/fixture/not-public";
        const string key = "sk-abcdefghijklmnopqrstuvwxyz";
        string text = $"Findings: {goal}, {token}, token=synthetic-password {path} {key}\r\nsafe\u0000\u202e";
        var job = Start();
        Assert.True(_store.FinishSideJob(job, SideJobStatus.Completed, text, [goal, token]));
        var summary = _store.SideJob(_id, job.Id)!.Summary;
        Assert.StartsWith("Findings", summary);
        Assert.EndsWith("\nsafe", summary);
        Assert.DoesNotContain("Findings", job.Receipt.ToString());
        var boundary = Start();
        string prefix = new string('a', 32764) + "🧪";
        Assert.True(_store.FinishSideJob(boundary, SideJobStatus.Completed, prefix + "🧪" + token, [token]));
        Assert.Equal(prefix, boundary.Receipt.Summary);
        Assert.Equal(32768, Encoding.UTF8.GetByteCount(boundary.Receipt.Summary!));
        var oversized = Start();
        Assert.True(_store.FinishSideJob(oversized, SideJobStatus.Completed, new string('b', 262145) + token));
        Assert.Null(oversized.Receipt.Summary);
        AssertAbsent(goal, token, path, key, "synthetic-password");
    }

    [Theory]
    [InlineData(SideJobStatus.Cancelled)]
    [InlineData(SideJobStatus.Failed)]
    [InlineData(SideJobStatus.Interrupted)]
    [InlineData(SideJobStatus.Incomplete)]
    public void FailedTasksCannotPersistDiagnosticsOrPartialResults(SideJobStatus status)
    {
        var job = Start();
        Assert.True(_store.FinishSideJob(job, status, "raw exception or partial text"));
        Assert.Null(job.Receipt.Summary);
        Assert.Equal(status, job.Receipt.Status);
        AssertAbsent("raw exception or partial text");
    }

    [Theory]
    [InlineData("sk-abcdefghijklmnopqrstuvwxyz")]
    [InlineData("vendor/model-with-secret")]
    [InlineData("https://example.test/secret")]
    [InlineData("bad\u202econtrol")]
    [InlineData("/home/fixture/private")]
    public void UnsafeModelLabelsDoNotLeakIntoTheReceiptOrUsage(string model)
    {
        var (session, route) = _store.ReadSideDestination(_id);
        var lease = _store.StartSideJob(session, route, SideJobKind.Background, model, knownSecrets: ["model-with-secret"]);
        Assert.True(_store.TryAddSideJobUsage(lease, new(1, 2)));
        Assert.Equal("[model withheld]", lease.Receipt.Model);
        Assert.Null(Assert.Single(_store.Usage().Models).Model);
        AssertAbsent(model);
    }

    [Fact]
    public void OnlyPrivateFindingsKeepSimpleSourceReferencesWithLineNumbers()
    {
        const string findings = "See src/Foo.cs:42 and tests/Store.Tests/Spec.cs:13:7 for the 50% change.";
        var job = Start();
        Assert.True(_store.FinishSideJob(job, SideJobStatus.Completed, findings));
        Assert.Equal(findings, job.Receipt.Summary);
        _store.Append(_id, new("user", "parent"));
        var child = Assert.Single(_store.StartWorkers(_id, 1));
        Assert.True(_store.FinishWorker(_id, child.Id, WorkerStatus.Completed, findings));
        Assert.Equal("See [path] and [path] for the 50% change.", _store.Worker(_id, child.Id)!.Summary);
    }

    [Theory]
    [InlineData("/src/Foo.cs:42")]
    [InlineData(@"C:\src\Foo.cs:42")]
    [InlineData("src/%2e%2e/Foo.cs:42")]
    [InlineData("src%252fFoo.cs:42")]
    [InlineData("src\u2215Foo.cs:42")]
    [InlineData("src\u202e/Foo.cs:42")]
    [InlineData("src/../Foo.cs:42")]
    [InlineData("src/.hidden/Foo.cs:42")]
    [InlineData("src/Foo.cs")]
    [InlineData("src/Foo.cs:42?query=leak")]
    [InlineData("src/ApiKey.cs:15")]
    [InlineData("lib/Credentials/Auth.ts:4")]
    [InlineData("https://example.test/src/Foo.cs:42")]
    [InlineData("src/SensitiveName.cs:23")]
    public void AmbiguousPathsAreNotPersistedAsCodeReferences(string path)
    {
        var job = Start();
        Assert.True(_store.FinishSideJob(job, SideJobStatus.Completed, "see " + path, ["SensitiveName"]));
        Assert.Equal("see [path]", _store.SideJob(_id, job.Id)!.Summary);
        AssertAbsent(path);
    }

    [Fact]
    public void PrivateJobsStayOutsideCopiesSearchTranscriptAndOtherScopes()
    {
        var parent = _store.Append(_id, new("user", "visible parent"));
        var selected = _store.SelectPromptBySequence(_id, parent.Sequence, Token);
        var job = Start();
        const string marker = "isolated-result-not-for-replay";
        Assert.True(_store.FinishSideJob(job, SideJobStatus.Completed, marker));
        Assert.DoesNotContain(marker, _store.ExportJson(_id));
        Assert.DoesNotContain(job.Id, _store.ExportJson(_id));
        Assert.DoesNotContain(marker, _store.ExportMarkdown(_id));
        Assert.Empty(_store.Search(marker));
        Assert.Equal(parent, Assert.Single(_store.ActiveMessages(_id)));
        Assert.Equal(parent, Assert.Single(_store.Observe(_id)!.Messages));
        Assert.Empty(_store.SideJobs(_store.Branch(_id).Id));
        Assert.Empty(_store.SideJobs(_store.BranchBefore(selected).Id));
        Assert.Empty(_store.SideJobs(_store.ImportJson(_store.ExportJson(_id)).Id));
        using var other = new SessionStore(Database, "other");
        Assert.Empty(other.SideJobs(_id));
        Assert.Null(other.SideJob(_id, job.Id));
        Assert.Null(_store.SideJob(_id, null!));
        Assert.Null(_store.SideJob(_id, job.Id[..8]));
        Assert.Null(_store.SideJob(_store.Create().Id, job.Id));
        _store.Archive(_id, true);
        Assert.Throws<KeyNotFoundException>(() => Start());
        Assert.Equal(job.Receipt, _store.SideJob(_id, job.Id));
        _store.Delete(_id);
        Assert.Empty(_store.SideJobs(_id));
        Assert.Equal(0L, Execute("SELECT count(*) FROM side_jobs"));
    }

    [Fact]
    public void PruningNeverDiscardsLiveWorkOrHistoricalUsage()
    {
        using var other = new SessionStore(Database);
        var live = Start(other);
        var recent = new List<string>();
        for (int i = 0; i < 53; i++)
        {
            var job = Start();
            recent.Add(job.Id);
            Assert.True(_store.TryAddSideJobUsage(job, new(1, 2)));
            Assert.True(_store.FinishSideJob(job, SideJobStatus.Completed, "result " + i));
        }
        var listed = _store.SideJobs(_id);
        Assert.Equal(51, listed.Count);
        Assert.Equal(live.Receipt, listed[0]);
        Assert.Equal(recent.AsEnumerable().Reverse().Take(50), listed.Skip(1).Select(item => item.Id));
        Assert.Null(_store.SideJob(_id, recent[0]));
        // Even a backwards wall clock cannot cause a late completion to be pruned on arrival.
        Execute("UPDATE side_jobs SET finished=finished+864000000000 WHERE finished IS NOT NULL");
        Assert.True(other.FinishSideJob(live, SideJobStatus.Completed, "late but valid"));
        Assert.Equal(live.Receipt, _store.SideJobs(_id)[0]);
        Assert.Equal(50L, Execute("SELECT count(*) FROM side_jobs"));
        Assert.Equal(53, _store.Usage().Requests);
        Assert.Equal(106, _store.Get(_id)!.OutputTokens);
        Assert.Empty(_store.Messages(_id));
    }

    private static string Nonce() => Guid.NewGuid().ToString("N");

    private static SideJobLease Api(SessionStore store, string id, string operation)
    {
        var (parent, route) = store.ReadSideDestination(id, true, Workspace);
        return store.StartApiSideJob(parent, route, SideJobKind.Background, Model, Workspace, operation);
    }

    [Fact]
    public void ApiReservationIsSeparateOneShotAndHasNoReadableOutput()
    {
        var id = _store.Create(workspace: Workspace, apiManaged: true).Id;
        var api = _store.Get(id)!;
        var local = _store.Get(_id)!;
        var operation = Nonce();
        Assert.Throws<KeyNotFoundException>(() => _store.StartSideJob(api, null, SideJobKind.Background, Model));
        Assert.Throws<KeyNotFoundException>(() => _store.StartApiSideJob(local, null, SideJobKind.Background, Model, Workspace, operation));
        Assert.Throws<KeyNotFoundException>(() => _store.StartApiSideJob(api, null, SideJobKind.Background, Model, null, operation));
        Assert.Throws<ArgumentException>(() => Api(_store, id, "bad operation"));
        Assert.Throws<ArgumentException>(() => Api(_store, id, "00000000000000000000000000000000"));
        using var peer = new SessionStore(Database);
        using var stranger = new SessionStore(Database, "other");
        Assert.Throws<KeyNotFoundException>(() => Api(stranger, id, operation));
        var lease = Api(_store, id, operation);
        Assert.Equal(operation, lease.Id);
        Assert.Throws<InvalidOperationException>(() => Api(peer, id, Nonce()));
        Assert.Empty(peer.SideJobs(id));
        Assert.Null(peer.SideJob(id, lease.Id));
        Assert.Null(peer.SideJob(_id, lease.Id));
        Assert.True(_store.TryAddSideJobUsage(lease, new(3, 5)));
        Assert.True(_store.FinishSideJob(lease, SideJobStatus.Completed, "api-answer-fixture"));
        Assert.Null(lease.Receipt.Summary);
        Assert.Equal(0L, Execute("SELECT count(*) FROM side_jobs"));
        Assert.Equal(1L, Execute("SELECT count(*) FROM api_side_admissions"));
        Assert.Throws<InvalidOperationException>(() => Api(peer, id, operation));
        Assert.Equal(1, _store.Usage().Requests);
        Assert.Empty(peer.Messages(id));
        AssertAbsent("api-answer-fixture");
        var second = Api(peer, id, Nonce());
        _store.SetWorkspace(id, null);
        _store.SetWorkspace(id, Workspace);
        Assert.False(peer.TryAddSideJobUsage(second, new(10, 4)));
        Assert.False(peer.FinishSideJob(second, SideJobStatus.Failed));
        Assert.Throws<InvalidOperationException>(() => Api(peer, id, second.Id));
        _store.Delete(id);
        Assert.Equal(0L, Execute("SELECT count(*) FROM api_side_admissions"));
    }

    [Fact]
    public void ApiApprovalCannotReviewRewoundTextOrRestartAnAbandonedRequest()
    {
        var id = _store.Create(workspace: Workspace, apiManaged: true).Id;
        var target = _store.Append(id, new("user", "review this"));
        var review = _store.ReadSideQuestion(id, true, Workspace, Token);
        var operation = Nonce();
        _store.ApiRewind(id, Workspace, target.Sequence, Nonce());
        _store.Append(id, new("user", "replacement"));
        Assert.Throws<InvalidOperationException>(() => _store.StartApiSideJob(review.Session, review.Route,
            SideJobKind.Review, Model, Workspace, operation, review));
        using (var peer = new SessionStore(Database))
        {
            var fresh = peer.ReadSideQuestion(id, true, Workspace, Token);
            var active = peer.StartApiSideJob(fresh.Session, fresh.Route, SideJobKind.Review, Model, Workspace, operation, fresh);
            Assert.Equal(SideJobKind.Review, active.Receipt.Kind);
        }
        Assert.Throws<InvalidOperationException>(() => Api(_store, id, operation));
        var background = Api(_store, id, Nonce());
        Assert.True(_store.FinishSideJob(background, SideJobStatus.Completed));
        Assert.Equal(2L, Execute("SELECT count(*) FROM api_side_admissions"));
        Assert.Equal(0L, Execute("SELECT count(*) FROM side_jobs"));
        Assert.Empty(_store.SideJobs(id));
    }

    [Fact]
    public void AFailedApiAdmissionDoesNotBurnItsNonce()
    {
        var id = _store.Create(workspace: Workspace, apiManaged: true).Id;
        var operation = Nonce();
        Execute("CREATE TRIGGER reject_job BEFORE INSERT ON side_jobs BEGIN SELECT RAISE(ABORT,'job'); END");
        Assert.Throws<SqliteException>(() => Api(_store, id, operation));
        Assert.Equal(0L, Execute("SELECT count(*) FROM api_side_admissions"));
        Execute("DROP TRIGGER reject_job");
        Assert.Equal(operation, Api(_store, id, operation).Id);
    }
}
