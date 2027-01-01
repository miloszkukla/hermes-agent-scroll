using System.Diagnostics;
using Hermes.Board;
using Hermes.Routines;
using Microsoft.Data.Sqlite;

namespace Hermes.Application.Tests;

public sealed partial class SessionRetentionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LosingOrReplacingAnObservedOwnerBlocksDeletionButNotRevocation(bool replace)
    {
        var path = _host.Board.DatabasePath;
        Assert.Empty(_host.Board.List());
        var review = Policy.Review("on", Token);
        File.Move(path, path + ".original");
        if (replace) File.Copy(path + ".original", path);
        Assert.Throws<InvalidOperationException>(() => Policy.Apply(review, Token));
        File.Move(path + ".original", path, true);
        Enable();
        var id = Archive();
        File.Move(path, path + ".original");
        if (replace) File.Copy(path + ".original", path);
        Reopen();
        Assert.False(Policy.Status(Token).EstimateAvailable);
        Assert.False(Policy.RunDue(token: Token).Ran);
        Assert.NotNull(_host.Store.Get(id));
        Assert.False(Apply("off").Enabled);
    }

    [Fact]
    public void NewlyObservedOwnerMustStillBePresentOnTheNextDay()
    {
        Enable();
        var id = Archive(89);
        Assert.Empty(_host.Board.List());
        Assert.True(Policy.RunDue(token: Token).Ran);
        File.Move(_host.Board.DatabasePath, _host.Board.DatabasePath + ".hidden");
        _clock.Now = Today.AddDays(1);
        Assert.False(Policy.RunDue(token: Token).Ran);
        Assert.NotNull(_host.Store.Get(id));
    }

    [Fact]
    public void LinkedOwnersArePreservedWithoutHidingOtherEligibleChats()
    {
        Enable();
        var board = Archive();
        var route = Archive();
        var history = Archive();
        var routine = Archive();
        var remoteJob = Archive();
        var http = Archive();
        var named = Archive();
        var ws = Archive();
        var free = Archive();
        var task = _host.Board.Create("Review");
        _host.Board.PrepareDispatch(task.Id).Start(board);
        Sql("""
            PRAGMA application_id=0x484D4731;
            PRAGMA user_version=1;
            CREATE TABLE routes(scope TEXT PRIMARY KEY, session TEXT NOT NULL);
            CREATE TABLE route_history(scope TEXT, session TEXT, title TEXT, title_key TEXT, selected INTEGER);
            INSERT INTO routes VALUES('owner',$id);
            """, route, Path.Combine(_profile.Home, "messaging.db"));
        Sql("INSERT INTO route_history VALUES('prior',$id,NULL,NULL,1)", history, Path.Combine(_profile.Home, "messaging.db"));
        const string inbox = """
            INSERT INTO routines(id,draft,created_at,run_count) VALUES('old','{}',1,0);
            INSERT INTO routine_runs(id,routine_id,scheduled_at,started_at,status,manual,missed_count)
                VALUES('fixture','old',1,1,'Running',0,0);
            INSERT INTO routine_inbox(run_id,routine_name,session_id) VALUES('fixture','test',$id);
            """;
        Sql(inbox, routine, _profile.RoutinesPath);
        var remotePath = Path.Combine(_profile.Home, "api-routines.db");
        _ = new RoutineScheduler(remotePath, (_, _) => throw new InvalidOperationException());
        Sql(inbox, remoteJob, remotePath);
        Sql("""
            CREATE TABLE turns(id TEXT, session TEXT, created INTEGER, retry TEXT, signature TEXT, snapshot TEXT);
            CREATE TABLE conversations(name TEXT, session TEXT);
            INSERT INTO turns VALUES('first',$id,1,NULL,NULL,'{}');
            """, http, Path.Combine(_profile.Home, "api-turns.db"));
        Sql("INSERT INTO conversations VALUES('legacy',$id)", named, Path.Combine(_profile.Home, "api-turns.db"));
        Sql("""
            CREATE TABLE api_sessions(id TEXT,source TEXT,request_id TEXT,signature TEXT,revision INTEGER,generation INTEGER,workspace TEXT);
            CREATE TABLE named_resolutions(request_id TEXT,id TEXT,signature TEXT);
            CREATE TABLE admissions(seq INTEGER,id TEXT,session_id TEXT,submission_id TEXT,signature TEXT,epoch INTEGER,
                                    status TEXT,outcome TEXT,generation INTEGER);
            CREATE TABLE input_rows(session_id TEXT,row_id INTEGER,submission_id TEXT);
            CREATE TABLE held_inputs(admission_id TEXT,session_id TEXT,position INTEGER,payload BLOB);
            CREATE TABLE edits(session_id TEXT,request_id TEXT,signature TEXT,result TEXT);
            CREATE TABLE rewind_edits(operation_id TEXT,session_id TEXT,request_id TEXT,target_id INTEGER,revision INTEGER,generation INTEGER);
            INSERT INTO api_sessions(id,source) VALUES($id,'api');
            """, ws, Path.Combine(_profile.Home, "api-sessions.db"));
        var state = Policy.Status(Token);
        Assert.True(state.EstimateAvailable, state.Summary);
        Assert.Equal(1, state.EligibleCount);
        var pass = Policy.RunDue(token: Token);
        Assert.True(pass.Ran, pass.Summary);
        Assert.Equal(1, pass.Deleted);
        Assert.Equal(8, pass.Skipped);
        Assert.Null(_host.Store.Get(free));
        foreach (var id in new[] { board, route, history, routine, remoteJob, http, named, ws })
            Assert.True(_host.Store.Get(id)?.Archived);
    }

    [Theory]
    [InlineData("history")]
    [InlineData("malformed")]
    [InlineData("orphan")]
    [InlineData("linked")]
    [InlineData("outbound")]
    [InlineData("authority")]
    [InlineData("draft")]
    [InlineData("routine")]
    public void UncertainOwnershipHoldsThePassAndInvalidatesEstimates(string kind)
    {
        if (kind == "linked" && OperatingSystem.IsWindows()) return;
        Enable();
        var id = Archive();
        switch (kind)
        {
            case "history":
                Sql("PRAGMA application_id=0x484D4731; PRAGMA user_version=1; CREATE TABLE routes(scope TEXT,session TEXT)",
                    database: Path.Combine(_profile.Home, "messaging.db"));
                break;
            case "malformed":
                Sql("""
                    PRAGMA application_id=0x484D4731;
                    PRAGMA user_version=1;
                    CREATE TABLE routes(scope TEXT,session TEXT);
                    CREATE TABLE route_history(scope TEXT,session TEXT,title TEXT,title_key TEXT,selected INTEGER);
                    INSERT INTO route_history VALUES('prior',$id || ' ',NULL,NULL,1)
                    """, id, Path.Combine(_profile.Home, "messaging.db"));
                break;
            case "orphan":
                File.WriteAllBytes(Path.Combine(_profile.Home, "api-routines.db-shm"), []);
                break;
            case "linked":
                File.CreateSymbolicLink(Path.Combine(_profile.Home, "messaging.db"), _profile.RoutinesPath);
                break;
            case "outbound":
                Directory.CreateDirectory(Path.Combine(_profile.Home, "a2a"));
                Sql("""
                    CREATE TABLE exchanges(message TEXT,owner TEXT,context TEXT,remote TEXT,sent TEXT,response TEXT,state TEXT,created TEXT);
                    INSERT INTO exchanges(owner) VALUES('opaque');
                    """, database: Path.Combine(_profile.Home, "a2a", "outbound.sqlite"));
                break;
            case "authority":
                Sql("CREATE VIEW api_sessions AS SELECT 1 AS id", database: Path.Combine(_profile.Home, "api-sessions.db"));
                break;
            case "draft":
                Sql("CREATE TABLE drafts(chat TEXT)", database: Path.Combine(_profile.Home, "desktop-drafts.db"));
                break;
            case "routine":
                File.Move(_profile.RoutinesPath, _profile.RoutinesPath + ".hidden");
                break;
        }
        Assert.False(Policy.Status(Token).EstimateAvailable);
        var pass = Policy.RunDue(token: Token);
        Assert.False(pass.Ran);
        Assert.Equal(0, pass.Deleted);
        Assert.NotNull(_host.Store.Get(id));
        Assert.DoesNotContain(_profile.Home, pass.Summary);
    }

    [Fact]
    public void SuccessfulAttachmentChangesRefreshAgeButEmptyLookupsAndRemovalsDoNot()
    {
        Enable();
        var consumed = Archive();
        var erased = Archive();
        var absent = Archive();
        var remote = Archive();
        SavedInputs.Save(_profile, "local", [new("chat", consumed, "", [], false), new("chat", erased, "", [], false)]);
        SavedInputs.Save(_profile, "gateway", [new("chat", remote, "remote", [], false)]);
        var path = Path.Combine(_profile.Home, "desktop-drafts.db");
        Sql("UPDATE draft_activity SET changed=1", database: path);
        Assert.NotNull(SavedInputs.Take(_profile, "local", "chat", consumed));
        SavedInputs.Remove(_profile, "local", "chat", erased);
        Assert.Null(SavedInputs.Take(_profile, "local", "chat", absent));
        SavedInputs.Remove(_profile, "local", "chat", absent);
        Assert.Equal(2, Policy.RunDue(token: Token).Deleted);
        Assert.True(_host.Store.Get(consumed)?.Archived);
        Assert.True(_host.Store.Get(erased)?.Archived);
        Assert.Null(_host.Store.Get(absent));
        Assert.Null(_host.Store.Get(remote));
    }

    [Fact]
    public void UnknownPolicyReceiptMissingOwnerAndLegacySchemasCannotAuthorizeDeletion()
    {
        Enable();
        var id = Archive();
        Sql("UPDATE retention_policies SET policy='{}'");
        Assert.False(Policy.Status(Token).Healthy);
        Assert.False(Policy.RunDue(token: Token).Ran);
        Assert.Throws<InvalidOperationException>(() => Policy.Review("on", Token));
        Sql("DELETE FROM retention_database");
        Assert.False(Policy.Status(Token).Healthy);
        Assert.NotNull(_host.Store.Get(id));
        _host.Dispose();
        Sql("PRAGMA user_version=2");
        _host = new AgentHost(_profile);
        Assert.NotNull(_host.Store.Get(id));
        Assert.False(Policy.Status(Token).Healthy);
        Assert.Throws<InvalidOperationException>(() => Policy.Review("on", Token));
    }

    [Fact]
    public void PreviewCannotCreateOptionalOwnerDatabasesAndExclusivePassBlocksLazyAndNewOwners()
    {
        Enable();
        var id = Archive();
        var board = new BoardStore(_profile.Home);
        var remote = Path.Combine(_profile.Home, "api-routines.db");
        var drafts = Path.Combine(_profile.Home, "desktop-drafts.db");
        Assert.Equal(1, Policy.Status(Token).EligibleCount);
        Assert.False(File.Exists(board.DatabasePath));
        Assert.False(File.Exists(remote));
        Assert.False(File.Exists(drafts));
        Exception? hostBlocked = null, boardBlocked = null, remoteBlocked = null, draftsBlocked = null, draftEditBlocked = null;
        Policy.BeforeDelete = () =>
        {
            hostBlocked = Record.Exception(() => { using var other = new AgentHost(_profile); });
            boardBlocked = Record.Exception(() => board.List());
            remoteBlocked = Record.Exception(() => new RoutineScheduler(remote, (_, _) => throw new InvalidOperationException()));
            draftsBlocked = Record.Exception(() => SavedInputs.Save(_profile, "local", [new("chat", id, "", [], false)]));
            draftEditBlocked = Record.Exception(() => _host.Store.SaveDraft(id, "typing"));
        };
        var result = Policy.RunDue(token: Token);
        Assert.IsType<IOException>(hostBlocked);
        Assert.IsType<IOException>(boardBlocked);
        Assert.IsType<IOException>(remoteBlocked);
        Assert.IsType<IOException>(draftsBlocked);
        Assert.IsType<IOException>(draftEditBlocked);
        Assert.False(File.Exists(board.DatabasePath));
        Assert.False(File.Exists(remote));
        Assert.False(File.Exists(drafts));
        Assert.Equal(1, result.Deleted);
        Assert.Empty(board.List());
    }

    [Fact]
    public async Task ADelayedAttachmentSaveRemainsProtectedThroughHostShutdown()
    {
        Enable();
        var id = Archive();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var save = Task.Run(() => SavedInputs.Save(_profile, "local", Hold()), Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            Reopen();
            Assert.False(Policy.RunDue(token: Token).Ran);
        }
        finally
        {
            release.Set();
            await save;
        }
        Assert.Equal(0, Policy.RunDue(token: Token).Deleted);
        Assert.Equal(id, Assert.Single(SavedInputs.Local(_profile)).Id);
        Assert.True(_host.Store.Get(id)?.Archived);

        IEnumerable<SavedInput> Hold()
        {
            started.SetResult();
            if (!release.Wait(TimeSpan.FromSeconds(20), Token)) throw new TimeoutException();
            yield return new("chat", id, "", [], false);
        }
    }

    [Fact]
    public void ReservedWalWriterBlocksInspectionAndNoDailyStampIsConsumed()
    {
        Enable();
        var id = Archive();
        using (var db = Open(_profile.RoutinesPath))
        using (db.BeginTransaction(deferred: false))
        {
            Assert.False(Policy.RunDue(token: Token).Ran);
            Assert.Null(Policy.Status(Token).LastRun);
        }
        Assert.Equal(1, Policy.RunDue(token: Token).Deleted);
        Assert.Null(_host.Store.Get(id));
    }

    [Fact]
    public async Task ASecondProcessWithADifferentRuntimeDirectoryCannotLoseItsOpenChat()
    {
        if (!OperatingSystem.IsLinux()) return;
        Enable();
        var id = Archive();
        var runtime = Directory.CreateDirectory(Path.Combine(_profile.Root, "peer-runtime"));
        string ready = Path.Combine(_profile.Root, "peer-ready");
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList =
            {
                typeof(SessionRetentionTests).Assembly.Location, "-method",
                typeof(RetentionPeerTests).FullName + "." + nameof(RetentionPeerTests.PeerProcess)
            }
        };
        start.Environment[RetentionPeerTests.PeerVariable] = _nonce;
        start.Environment["XDG_RUNTIME_DIR"] = runtime.FullName;
        using var peer = Process.Start(start)!;
        try
        {
            var elapsed = Stopwatch.StartNew();
            while (!File.Exists(ready) && !peer.HasExited && elapsed.Elapsed < TimeSpan.FromSeconds(30))
                await Task.Delay(50, Token);
            Assert.True(File.Exists(ready), peer.HasExited
                ? await peer.StandardOutput.ReadToEndAsync(Token) + await peer.StandardError.ReadToEndAsync(Token)
                : "A synthetic owner did not register in time.");
            Assert.False(Policy.RunDue(token: Token).Ran);
            Assert.NotNull(_host.Store.Get(id));
        }
        finally
        {
            if (!peer.HasExited) peer.Kill(entireProcessTree: true);
            await peer.WaitForExitAsync(Token);
        }
        Assert.Equal(1, Policy.RunDue(token: Token).Deleted);
    }
}

public sealed class RetentionPeerTests
{
    internal const string PeerVariable = "HERMES_RETENTION_SYNTHETIC_CLIENT";

    [Fact]
    public async Task PeerProcess()
    {
        if (Environment.GetEnvironmentVariable(PeerVariable) is not { } nonce || !Guid.TryParseExact(nonce, "N", out _))
            return;
        var root = Path.Combine(Path.GetTempPath(), "HermesRetention-" + nonce);
        Assert.True(Directory.Exists(Path.Combine(root, "peer-runtime")));
        using var peer = new AgentHost(new Profile(root));
        File.WriteAllBytes(Path.Combine(root, "peer-ready"), []);
        await Task.Delay(TimeSpan.FromSeconds(45), TestContext.Current.CancellationToken);
    }
}
