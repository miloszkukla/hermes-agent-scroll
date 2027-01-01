using System.Security.Cryptography;
using System.Text;
using Hermes.Storage;
using Microsoft.Data.Sqlite;

namespace Hermes.Application.Tests;

public sealed partial class SessionRetentionTests : IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Today = DateTimeOffset.UtcNow.AddDays(-4);
    private readonly string _nonce = Guid.NewGuid().ToString("N");
    private readonly FixtureClock _clock = new(Today.AddDays(-200));
    private readonly Profile _profile;
    private AgentHost _host;
    private SessionRetention Policy => _host.Retention;

    private sealed class FixtureClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static string Root(string nonce) => Path.Combine(Path.GetTempPath(), "HermesRetention-" + nonce);

    public SessionRetentionTests()
    {
        _profile = new Profile(Root(_nonce));
        _host = new AgentHost(_profile);
        Policy.Clock = _clock;
    }

    private void Reopen()
    {
        _host.Dispose();
        _host = new AgentHost(_profile);
        Policy.Clock = _clock;
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false, DefaultTimeout = 1
        }.ToString());
        connection.Open();
        return connection;
    }

    private void Sql(string sql, string? id = null, string? database = null)
    {
        using var db = Open(database ?? _profile.SessionsPath);
        using var command = db.CreateCommand();
        command.CommandText = sql;
        if (id != null) command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    private RetentionStatus Apply(string action) => Policy.Apply(Policy.Review(action, Token), Token);

    private void Enable()
    {
        var status = Apply("on");
        Assert.True(status.Enabled, status.Summary);
        Assert.Equal(_clock.Now, status.ActivatedAt);
        _clock.Now = Today;
    }

    private string Archive(int days = 100, bool interactive = true, bool explicitArchive = true, bool messages = true)
    {
        var chat = interactive ? _host.CreateInteractiveChat() : _host.CreateChat();
        if (messages)
        {
            _host.Store.Append(chat.Id, new("user", "question"));
            _host.Store.Append(chat.Id, new("assistant", "reply"));
        }
        if (explicitArchive) _host.ArchiveInteractiveChat(chat.Id, true);
        else _host.ArchiveChat(chat.Id, true);
        using var db = Open(_profile.SessionsPath);
        using var tx = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            UPDATE sessions SET created=$created, updated=$updated WHERE id=$id AND archived=1;
            UPDATE messages SET timestamp=$updated WHERE session_id=$id;
            UPDATE retention_origins SET created=$created, archived_at=$archive, activity=0
                WHERE session_id=$id AND archived_at IS NOT NULL;
            """;
        var archive = Today.AddDays(-days);
        command.Parameters.AddWithValue("$created", archive.AddHours(-2).UtcTicks);
        command.Parameters.AddWithValue("$updated", archive.AddHours(-1).UtcTicks);
        command.Parameters.AddWithValue("$archive", archive.UtcTicks);
        command.Parameters.AddWithValue("$id", chat.Id);
        command.ExecuteNonQuery();
        tx.Commit();
        return chat.Id;
    }

    [Fact]
    public void AdviceRequiresAnActualLowDiskAndAnExplicitReviewedChoice()
    {
        const long gib = 1L << 30;
        Assert.False(SessionRetention.IsLow(0, 0));
        Assert.False(SessionRetention.IsLow(-1, gib));
        Assert.True(SessionRetention.IsLow(2 * gib - 1, 3 * gib));
        Assert.False(SessionRetention.IsLow(2 * gib, 20 * gib));
        Assert.True(SessionRetention.IsLow(2 * gib, 30 * gib));
        Assert.False(SessionRetention.IsLow(20 * gib, 500 * gib));
        Assert.True(SessionRetention.IsLow(20 * gib - 1, 500 * gib));
        var state = Policy.Status(Token);
        Assert.True(state.Healthy, state.Summary);
        Assert.Equal(RetentionChoice.Undecided, state.Choice);
        Assert.False(state.Enabled);
        Assert.Equal(90, state.Days);
        Assert.False(Policy.RunDue(token: Token).Ran);
        Assert.Throws<ArgumentException>(() => Policy.Review("delete", Token));
        var proposal = Policy.Review(" YES ", Token);
        Assert.Contains("Permanent deletion", proposal.Details);
        Assert.Contains("no undo", proposal.Details);
        Assert.Contains("90 full days", proposal.Details);
        Assert.False(Policy.Status(Token).Enabled);
        Assert.True(Policy.Apply(proposal, Token).Enabled);
        Assert.Throws<InvalidOperationException>(() => Policy.Apply(proposal, Token));
    }

    [Fact]
    public void SnoozeAndOffSurviveRestartAndDoNotTurnOffAnApprovedOnByAccident()
    {
        var later = Apply("snooze");
        Assert.Equal(RetentionChoice.Later, later.Choice);
        Assert.Equal(_clock.Now.AddDays(7), later.SnoozedUntil);
        Assert.False(later.ShouldAsk);
        Reopen();
        Assert.Equal(later.SnoozedUntil, Policy.Status(Token).SnoozedUntil);
        _clock.Now = _clock.Now.AddDays(7);
        Assert.Equal(RetentionChoice.Undecided, Policy.Status(Token).Choice);
        var on = Apply("enable");
        Assert.True(on.Enabled);
        var retained = Apply("later");
        Assert.True(retained.Enabled);
        Assert.Equal(on.ActivatedAt, retained.ActivatedAt);
        var off = Apply("disable");
        Assert.False(off.Enabled);
        Assert.Null(off.SnoozedUntil);
        Reopen();
        Assert.Equal(RetentionChoice.Off, Policy.Status(Token).Choice);
        Assert.False(Policy.Status(Token).ShouldAsk);
    }

    [Fact]
    public void PolicyReceiptsCannotCrossHostsOrSurviveChangedDecisions()
    {
        var stale = Policy.Review("on", Token);
        var foreign = Policy.Review("on", Token);
        Apply("no");
        Assert.Throws<InvalidOperationException>(() => Policy.Apply(stale, Token));
        Reopen();
        Assert.Throws<InvalidOperationException>(() => Policy.Apply(foreign, Token));
        Assert.False(Policy.Status(Token).Enabled);
    }

    [Fact]
    public void ApplyAndOpeningAHostNeverPruneAndEligibilityIsStrictlyProspective()
    {
        Enable();
        var due = Archive(90);
        var recent = Archive(89);
        var before = Archive(201);
        var exact = Archive(200);
        var service = Archive(interactive: false);
        var automatic = Archive(explicitArchive: false);
        Reopen();
        var status = Policy.Status(Token);
        Assert.True(status.EstimateAvailable, status.Summary);
        Assert.Equal(1, status.EligibleCount);
        Assert.Equal(13, status.EstimatedBytes);
        Assert.NotNull(_host.Store.Get(due));
        Assert.Null(status.LastRun);
        var run = Policy.RunDue(token: Token);
        Assert.True(run.Ran, run.Summary);
        Assert.Equal(1, run.Deleted);
        Assert.Null(_host.Store.Get(due));
        foreach (var id in new[] { recent, before, exact, service, automatic })
            Assert.True(_host.Store.Get(id)?.Archived);
        Assert.Equal(Today, Policy.Status(Token).LastRun);
        Assert.False(Policy.RunDue(token: Token).Ran);
        Reopen();
        _clock.Now = Today.AddDays(1).AddTicks(-1);
        Assert.False(Policy.RunDue(token: Token).Ran);
        _clock.Now = Today.AddDays(1);
        Assert.Equal(1, Policy.RunDue(token: Token).Deleted);
        Assert.Null(_host.Store.Get(recent));
    }

    [Fact]
    public void PrivateStartupIsConsumedBeforeAnyDecisionEvenWhenInitiallyOff()
    {
        var first = Policy.StartPrivateClient(Token);
        Assert.False(first.Run.Ran);
        Assert.Equal(Policy.Status(Token).ShouldAsk, first.ShouldAsk);
        Enable();
        var id = Archive();
        var repeated = Policy.StartPrivateClient(Token);
        Assert.False(repeated.Run.Ran);
        Assert.False(repeated.ShouldAsk);
        Assert.NotNull(_host.Store.Get(id));
        Assert.Null(Policy.Status(Token).LastRun);
        Reopen();
        var next = Policy.StartPrivateClient(Token);
        Assert.Equal(1, next.Run.Deleted);
        Assert.False(next.ShouldAsk);
        Assert.Null(_host.Store.Get(id));
        _clock.Now = Today.AddDays(1);
        Assert.False(Policy.StartPrivateClient(Token).Run.Ran);
    }

    [Fact]
    public void CancelledStartupCannotRunLaterAgainstAnOpenClient()
    {
        Enable();
        var id = Archive();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        lifetime.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => Policy.StartPrivateClient(lifetime.Token));
        Assert.False(Policy.StartPrivateClient(Token).Run.Ran);
        Assert.NotNull(_host.Store.Get(id));
    }

    [Fact]
    public void ServingAnApiPreventsApprovalAndStartupMaintenance()
    {
        using (_host.PinApiSettings(_host.Settings, ["isolated-server-credential"]))
            Assert.Throws<InvalidOperationException>(() => Apply("on"));
        Enable();
        var id = Archive();
        using (_host.PinApiSettings(_host.Settings, ["isolated-server-credential"]))
            Assert.False(Policy.StartPrivateClient(Token).Run.Ran);
        Assert.False(Policy.StartPrivateClient(Token).Run.Ran);
        Assert.NotNull(_host.Store.Get(id));
        Assert.Null(Policy.Status(Token).LastRun);
    }

    [Fact]
    public void ReactivationDoesNotSweepExistingArchives()
    {
        Enable();
        var id = Archive();
        Apply("off");
        Assert.False(Policy.RunDue(token: Token).Ran);
        var next = Apply("on");
        Assert.Equal(Today.AddDays(90), next.NextRun);
        Assert.False(Policy.RunDue(token: Token).Ran);
        Assert.NotNull(_host.Store.Get(id));
    }

    [Fact]
    public void DraftAndMetadataChangesRefreshAgeEvenWhenUndone()
    {
        Enable();
        var id = Archive();
        var rename = Archive();
        var pin = Archive();
        _host.Store.SaveDraft(id, "typing");
        Assert.True(_host.Store.TrySaveDraft(id, "typing", ""));
        _host.Store.Rename(rename, "new title");
        _host.Store.Rename(rename, "New chat");
        _host.Store.Pin(pin, true);
        _host.Store.Pin(pin, false);
        Assert.Equal(0, Policy.Status(Token).EligibleCount);
        Assert.Equal(0, Policy.RunDue(token: Token).Deleted);
        Assert.All(new[] { id, rename, pin }, id => Assert.NotNull(_host.Store.Get(id)));
    }

    [Fact]
    public void VisitingOrLeavingAnArchiveRestartsOnlyItsInactivityClockAcrossLaunches()
    {
        Enable();
        var old = Archive();
        var opened = Archive();
        var other = Archive();
        var before = _host.Store.Get(opened)!;
        _profile.Save(_profile.Load() with { LastSession = old });
        Reopen();
        Assert.Equal(2, Policy.Status(Token).EligibleCount);
        _host.RememberSession(opened);
        Reopen();
        _host.RememberSession(null);
        Reopen();
        Assert.Equal(before, _host.Store.Get(opened));
        Assert.Equal(1, Policy.Status(Token).EligibleCount);
        var run = Policy.RunDue(token: Token);
        Assert.Equal(1, run.Deleted);
        Assert.Contains("removed 1 eligible chat and kept 0 protected or changed chats", run.Summary);
        Assert.Null(_host.Store.Get(other));
        _clock.Now = Today.AddDays(90).AddTicks(-1);
        Assert.Equal(0, Policy.Status(Token).EligibleCount);
        _clock.Now = Today.AddDays(90);
        Assert.Equal(2, Policy.Status(Token).EligibleCount);
        Assert.Equal(2, Policy.RunDue(token: Token).Deleted);
        Assert.Null(_host.Store.Get(opened));
        Assert.Null(_host.Store.Get(old));
    }

    [Fact]
    public void PersistentRuntimeAndLiveSelectionsClaimsAndLocalAttachmentsStayProtected()
    {
        Enable();
        var persisted = Archive();
        var temporary = Archive();
        var disk = Archive();
        var live = Archive();
        var claimed = Archive();
        var drafts = Archive();
        var permitted = Archive();
        _host.RememberSession(persisted);
        _host.ConfigureTemporary(_host.Settings with { LastSession = temporary });
        _profile.Save(_profile.Load() with { LastSession = disk });
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(claimed)));
        using var hold = new FileStream(Path.Combine(_profile.Home, "leases", hash), FileMode.OpenOrCreate,
            FileAccess.Write, FileShare.None);
        SavedInputs.Save(_profile, "local", [new("chat", drafts, "", [new("a.md", "text/plain", "QQ==")], false)]);
        var run = Policy.RunDue(new HashSet<string> { live }, Token);
        Assert.True(run.Ran, run.Summary);
        Assert.Equal(1, run.Deleted);
        Assert.Null(_host.Store.Get(permitted));
        foreach (var id in new[] { persisted, temporary, disk, live, claimed, drafts })
            Assert.NotNull(_host.Store.Get(id));
        Assert.Equal(drafts, Assert.Single(SavedInputs.Local(_profile)).Id);
    }

    [Fact]
    public void AnotherIdleHostAndAnotherOpenStorePreventActivationAndExecution()
    {
        using (var other = new AgentHost(_profile))
        {
            Assert.Throws<InvalidOperationException>(() => Apply("on"));
            Assert.False(Policy.Status(Token).Enabled);
            Assert.Equal(RetentionChoice.Off, Apply("off").Choice);
        }
        Enable();
        var id = Archive();
        using (var other = new AgentHost(_profile))
        {
            Assert.False(Policy.RunDue(token: Token).Ran);
            Assert.NotNull(other.Store.Get(id));
        }
        using (var store = new SessionStore(_profile.SessionsPath, _profile.Name))
            Assert.False(Policy.RunDue(token: Token).Ran);
        Assert.Equal(1, Policy.RunDue(token: Token).Deleted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PauseBeforeAndDuringMaintenanceCannotBeBypassed(bool global)
    {
        Enable();
        var id = Archive();
        _host.Pause.Engage(global: global);
        Assert.False(Policy.RunDue(token: Token).Ran);
        Assert.True(_host.Pause.Resume(global));
        Policy.BeforeDelete = () => _host.Pause.Engage(global: global);
        var run = Policy.RunDue(token: Token);
        Assert.True(run.Ran, run.Summary);
        Assert.Equal(0, run.Deleted);
        Assert.NotNull(_host.Store.Get(id));
        Assert.True(_host.Pause.Resume(global));
        Assert.False(Policy.RunDue(token: Token).Ran);
    }

    [Fact]
    public void CancellationAfterReservationDoesNotGetRetriedToday()
    {
        Enable();
        var id = Archive();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Policy.BeforeDelete = cancellation.Cancel;
        Assert.ThrowsAny<OperationCanceledException>(() => Policy.RunDue(token: cancellation.Token));
        Reopen();
        Assert.Equal(Today, Policy.Status(Token).LastRun);
        Assert.False(Policy.RunDue(token: Token).Ran);
        Assert.NotNull(_host.Store.Get(id));
    }

    [Theory]
    [InlineData("past")]
    [InlineData("jump")]
    [InlineData("choices")]
    [InlineData("settings")]
    [InlineData("ledger")]
    [InlineData("orphan")]
    public void AFinalCheckRejectsChangedConditions(string change)
    {
        Enable();
        var id = Archive();
        Policy.BeforeDelete = () =>
        {
            switch (change)
            {
                case "past": _clock.Now = Today.AddSeconds(-1); break;
                case "jump": _clock.Now = Today.AddHours(1); break;
                case "choices": Sql("DELETE FROM retention_policies"); break;
                case "settings": File.WriteAllText(_profile.SettingsPath, "{}"); break;
                case "ledger": File.WriteAllBytes(Path.Combine(_profile.Home, "messaging.db"), []); break;
                case "orphan": File.WriteAllBytes(Path.Combine(_profile.Home, "api-turns.db-wal"), []); break;
            }
        };
        var run = Policy.RunDue(token: Token);
        Assert.True(run.Ran, run.Summary);
        Assert.Equal(0, run.Deleted);
        Assert.NotNull(_host.Store.Get(id));
    }

    [Fact]
    public void BoundedEstimateAndLimitedPassLeaveTheRestForAnotherDay()
    {
        Enable();
        var ids = Enumerable.Range(0, 102).Select(_ => Archive(messages: false)).ToList();
        var status = Policy.Status(Token);
        Assert.True(status.Truncated);
        Assert.Equal(100, status.EligibleCount);
        Assert.Equal(100, Policy.RunDue(token: Token).Deleted);
        Assert.Equal(2, ids.Count(id => _host.Store.Get(id) != null));
        _clock.Now = Today.AddDays(1);
        Assert.Equal(2, Policy.RunDue(token: Token).Deleted);
    }

    public void Dispose()
    {
        _host.Dispose();
        Directory.Delete(_profile.Root, recursive: true);
    }
}
