using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;

namespace Hermes.Storage.Tests;

public sealed partial class WorkerOutcomeTests
{
    [DllImport("libc", EntryPoint = "dup")]
    private static extern int DuplicateMarker(SafeFileHandle file);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ForkedCopiesDoNotKeepAReleasedMarkerLocked(bool exclusive)
    {
        if (OperatingSystem.IsWindows()) return;
        using var store = new SessionStore(Database);
        var databaseId = DatabaseIdentity.Read(Database)!.Value;
        string token = Guid.NewGuid().ToString("N");
        using var marker = new LifetimeFile(Database, databaseId, token, true, exclusive);
        // dup shares the same open file description as a fork before exec.
        using var inherited = new SafeFileHandle(DuplicateMarker(marker.Handle), true);
        Assert.False(inherited.IsInvalid);
        Assert.Throws<IOException>(() => new LifetimeFile(Database, databaseId, token, false, !exclusive));

        marker.Dispose();
        using var replacement = new LifetimeFile(Database, databaseId, token, false, !exclusive);
        marker.Dispose();
        Assert.Throws<IOException>(() => new LifetimeFile(Database, databaseId, token, false, true));
        replacement.Recheck();
    }

    [Fact]
    public void UnlockingOneSharedMarkerDoesNotReleaseAnIndependentOwner()
    {
        using var store = new SessionStore(Database);
        var databaseId = DatabaseIdentity.Read(Database)!.Value;
        string token = Guid.NewGuid().ToString("N");
        using (var creator = new LifetimeFile(Database, databaseId, token, true, true)) creator.Recheck();
        using var first = new LifetimeFile(Database, databaseId, token, false, false);
        using var other = new LifetimeFile(Database, databaseId, token, false, false);
        Parallel.For(0, 12, _ => first.Dispose());
        other.Recheck();
        Assert.Throws<IOException>(() => new LifetimeFile(Database, databaseId, token, false, true));
        other.Dispose();
        using var final = new LifetimeFile(Database, databaseId, token, false, true);
        final.Recheck();
    }

    [Fact]
    public void LinuxMarkerOpensSelectTheArchitectureSpecificLinkAndFolderFlags()
    {
        Assert.Equal((0x20000, 0x10000), LifetimeFile.LinuxFlags(Architecture.X64));
        Assert.Equal((0x20000, 0x10000), LifetimeFile.LinuxFlags(Architecture.X86));
        Assert.Equal((0x8000, 0x4000), LifetimeFile.LinuxFlags(Architecture.Arm64));
        Assert.Equal((0x8000, 0x4000), LifetimeFile.LinuxFlags(Architecture.Arm));
        Assert.Throws<PlatformNotSupportedException>(() => LifetimeFile.LinuxFlags(Architecture.Wasm));
    }

    [Fact]
    public void OnlyTheOriginalPrivateWorkerMarkerCanEstablishAbandonment()
    {
        using var owner = new SessionStore(Database);
        using var observer = new SessionStore(Database);
        var id = Chat(owner);
        var worker = Assert.Single(owner.StartWorkers(id, 1));
        string marker = Assert.Single(Directory.GetFiles(_root.FullName, "*.hermes-live-*"));
        owner.Dispose();
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(marker));
        var original = marker + ".held";
        File.Move(marker, original);
        CheckBusy();

        File.Copy(original, marker);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(marker, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        CheckBusy();
        Assert.Equal(File.ReadAllBytes(original), File.ReadAllBytes(marker));
        File.Delete(marker);
        Directory.CreateDirectory(marker);
        CheckBusy();
        Directory.Delete(marker);
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(marker, original);
            CheckBusy();
            File.Delete(marker);
        }

        File.Move(original, marker);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(marker, UnixFileMode.None);
            CheckBusy();
            File.SetUnixFileMode(marker, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        byte[] proof = File.ReadAllBytes(marker);
        File.WriteAllBytes(marker, [.. proof.AsSpan(0, proof.Length - 1), proof[^1] == '0' ? (byte)'1' : (byte)'0']);
        CheckBusy();
        File.WriteAllBytes(marker, proof);
        Assert.Equal(WorkerStatus.Interrupted, observer.Worker(id, worker.Id)!.Status);
        Assert.Equal(1, observer.InterruptWorkers(id));
        Assert.False(File.Exists(marker));
        Assert.Equal(0L, Execute("SELECT count(*) FROM lifetime_markers"));

        void CheckBusy()
        {
            Assert.Equal(WorkerStatus.Running, observer.Worker(id, worker.Id)!.Status);
            Assert.Equal(0, observer.InterruptWorkers(id));
            Assert.Throws<InvalidOperationException>(() => observer.StartWorkers(id, 1));
            Assert.Equal(0, observer.ReviewLegacyOperations().Total);
        }
    }

    [Fact]
    public void LosingAnOwnerMarkerCannotAuthorizeAdditionalJobsFromThatInstance()
    {
        if (OperatingSystem.IsWindows()) return; // Windows locks already exclude unlink.
        using var owner = new SessionStore(Database);
        using var peer = new SessionStore(Database);
        string first = Chat(owner), second = Chat(owner);
        var worker = Assert.Single(owner.StartWorkers(first, 1));
        File.Delete(Assert.Single(Directory.GetFiles(_root.FullName, "*.hermes-live-*")));
        Assert.Throws<IOException>(() => owner.StartWorkers(second, 1));
        Assert.Empty(peer.Workers(second));
        Assert.Equal(worker, Assert.Single(peer.Workers(first)));
        owner.Dispose();
        Assert.Equal(0, peer.InterruptWorkers(first));
        Assert.Equal(worker, Assert.Single(peer.Workers(first)));
    }

    [Fact]
    public void ObserverProbesCanOverlapAndAnOpenProbeCannotBeMistakenForAnOwner()
    {
        using var owner = new SessionStore(Database);
        using var first = new SessionStore(Database);
        using var second = new SessionStore(Database);
        string id = Chat(owner);
        owner.StartWorkers(id, 3);
        string token = Assert.IsType<string>(Execute("SELECT owner FROM worker_outcomes LIMIT 1"));
        string stamp = Assert.IsType<string>(Execute("SELECT stamp FROM lifetime_markers"));
        var databaseId = DatabaseIdentity.Read(Database)!.Value;
        Assert.Throws<IOException>(() => new LifetimeFile(Database, databaseId, token, false, false, stamp));
        owner.Dispose();
        using (var probe = new LifetimeFile(Database, databaseId, token, false, false, stamp))
        {
            Assert.All(first.Workers(id), item => Assert.Equal(WorkerStatus.Interrupted, item.Status));
            Assert.Equal(3, second.InterruptWorkers(id));
            Assert.Equal(0, first.InterruptWorkers(id));
            probe.Recheck();
            Assert.Single(Directory.GetFiles(_root.FullName, "*.hermes-live-*"));
        }
        using var cleanup = new SessionStore(Database);
        Assert.Empty(Directory.GetFiles(_root.FullName, "*.hermes-live-*"));
        Assert.Equal(0L, Execute("SELECT count(*) FROM lifetime_markers"));
    }

    [Fact]
    public void SweepingAnUncommittedFilePreservesOtherFilesAndNeverRecreatesTheOriginal()
    {
        using var observer = new SessionStore(Database);
        var databaseId = DatabaseIdentity.Read(Database)!.Value;
        var token = Guid.NewGuid().ToString("N");
        string path = LifetimeFile.Prefix(Database) + token;
        string foreign = LifetimeFile.Prefix(Database) + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(foreign, "other file"u8.ToArray());
        using (var marker = new LifetimeFile(Database, databaseId, token, true, true))
        {
            using var live = new SessionStore(Database);
            marker.Recheck();
            Assert.True(File.Exists(path));
        }
        using var sweep = new SessionStore(Database);
        Assert.False(File.Exists(path));
        Assert.Equal("other file"u8.ToArray(), File.ReadAllBytes(foreign));
        Assert.Throws<IOException>(() => new LifetimeFile(Database, databaseId, token, false, false));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void ALinkedDirectoryCannotRedirectMarkerCreation()
    {
        if (OperatingSystem.IsWindows()) return;
        using var owner = new SessionStore(Database);
        var id = Chat(owner);
        string link = Path.Combine(_root.FullName, "alias");
        Directory.CreateSymbolicLink(link, _root.FullName);
        using var peer = new SessionStore(Path.Combine(link, "conversations.db"));
        Assert.Throws<IOException>(() => peer.StartWorkers(id, 1));
        Assert.Empty(owner.Workers(id));
        Assert.Empty(Directory.GetFiles(_root.FullName, "*.hermes-live-*"));
        Directory.Delete(link);
    }
}

public sealed partial class SideJobTests
{
    [Fact]
    public void RolledBackReservationsAndRepeatedSettlementsLeaveOnlyAJointOwner()
    {
        Execute("CREATE TRIGGER stop_job BEFORE INSERT ON side_jobs BEGIN SELECT RAISE(ABORT,'rollback'); END");
        Assert.Throws<SqliteException>(() => Supervised(_store));
        Assert.Empty(Directory.GetFiles(_root.FullName, "*.hermes-live-*"));
        Assert.Equal(0L, Execute("SELECT count(*) FROM lifetime_markers"));
        Execute("DROP TRIGGER stop_job");
        var observed = new HashSet<string>();
        for (int i = 0; i < 32; ++i)
        {
            using var lease = Supervised(_store);
            Assert.NotNull(lease);
            Assert.True(observed.Add(lease.Ticket));
            Assert.Equal(2, Directory.GetFiles(_root.FullName, "*.hermes-live-*").Length);
            Assert.True(_store.FinishSideJob(lease, SideJobStatus.Completed));
            Assert.False(File.Exists(LifetimeFile.Prefix(Database) + lease.Ticket));
        }
        Assert.Single(Directory.GetFiles(_root.FullName, "*.hermes-live-*"));
        Assert.Equal(1L, Execute("SELECT count(*) FROM lifetime_markers"));
        _store.Dispose();
        Assert.Empty(Directory.GetFiles(_root.FullName, "*.hermes-live-*"));
        Assert.Equal(0L, Execute("SELECT count(*) FROM lifetime_markers"));
    }

    [Fact]
    public void RecoveringADeadProcessCollectsItsOwnerAndItsProviderTicket()
    {
        using var owner = new SessionStore(Database);
        using var job = Supervised(owner);
        Assert.NotNull(job);
        owner.Dispose();
        job.Dispose();
        Assert.Equal(2, Directory.GetFiles(_root.FullName, "*.hermes-live-*").Length);
        Assert.Equal(SideJobStatus.Interrupted, _store.SideJob(_id, job.Id)!.Status);
        Assert.Equal(0L, Execute("SELECT count(*) FROM side_executions"));
        Assert.Equal(0L, Execute("SELECT count(*) FROM lifetime_markers"));
        Assert.Empty(Directory.GetFiles(_root.FullName, "*.hermes-live-*"));
    }

    [Fact]
    public void RetainedSlotsAreCollectedAfterProviderReleaseOrTheNextProfileOpen()
    {
        using var owner = new SessionStore(Database);
        using var first = Supervised(owner);
        Assert.NotNull(first);
        Assert.True(owner.FinishSideJob(first, SideJobStatus.Cancelled, retainExecution: true));
        Assert.Equal(1L, Execute("SELECT count(*) FROM side_executions"));
        first.Dispose();
        Assert.Equal(0L, Execute("SELECT count(*) FROM side_executions"));
        Assert.False(File.Exists(LifetimeFile.Prefix(Database) + first.Ticket));

        using var second = Supervised(owner);
        Assert.NotNull(second);
        Assert.True(owner.FinishSideJob(second, SideJobStatus.Cancelled, retainExecution: true));
        owner.Dispose();
        using var observer = new SessionStore(Database);
        Assert.Equal(1L, Execute("SELECT count(*) FROM side_executions"));
        second.Dispose();
        using var unrelated = new SessionStore(Database, "other");
        Assert.Equal(1L, Execute("SELECT count(*) FROM side_executions"));
        using var reopened = new SessionStore(Database);
        Assert.Equal(0L, Execute("SELECT count(*) FROM side_executions"));
        Assert.Empty(Directory.GetFiles(_root.FullName, "*.hermes-live-*"));
    }

    [Fact]
    public void AReplacedProviderSlotCannotBeSpentOrReadmitted()
    {
        using var owner = new SessionStore(Database);
        using var job = Supervised(owner);
        using var sibling = Supervised(_store);
        Assert.NotNull(job);
        Assert.NotNull(sibling);
        Assert.True(owner.FinishSideJob(job, SideJobStatus.Cancelled, retainExecution: true));
        owner.Dispose();
        job.Dispose();
        string path = LifetimeFile.Prefix(Database) + job.Ticket;
        File.Move(path, path + ".original");
        Assert.Null(Supervised(_store));
        File.Copy(path + ".original", path);
        Assert.Null(Supervised(_store));
        Assert.Equal(2L, Execute("SELECT count(*) FROM side_executions"));
        File.Delete(path);
        File.Move(path + ".original", path);
        using var replacement = Supervised(_store);
        Assert.NotNull(replacement);
        Assert.False(File.Exists(path));
    }
}

public sealed partial class LibraryInboxTests
{
    [Fact]
    public async Task CompetingProbesKeepAnIndependentClaimAliveAndRecoverOnceAfterRelease()
    {
        var item = Stage();
        using var owner = new SessionStore(Database, "work");
        using var third = new SessionStore(Database, "work");
        using var lease = owner.ClaimLibraryItem(owner.ReadLibraryItem(item.Id)!);
        owner.Dispose();
        SessionStore[] readers = [_store, _peer, third];
        async Task<LibraryItem[]> Observe() => await Task.WhenAll(readers.Select(store =>
            Task.Run(() => store.ReadLibraryItem(item.Id)!.Item, Token)));
        Assert.All(await Observe(), row => Assert.Equal(lease.Item, row));
        lease.Dispose();
        var final = await Observe();
        Assert.All(final, row => Assert.Equal(LibraryStatus.Interrupted, row.Status));
        Assert.Single(final.Distinct());
        Assert.All(await Observe(), row => Assert.Equal(final[0], row));
        Assert.Empty(Directory.GetFiles(_root.FullName, "*.hermes-live-*"));
    }

    [Fact]
    public void MissingMetadataDoesNotTurnANewClaimIntoAnInterruptibleLegacyEntry()
    {
        var entry = Stage();
        using var lease = _store.ClaimLibraryItem(_store.ReadLibraryItem(entry.Id)!);
        lease.Dispose();
        Sql("DELETE FROM lifetime_markers");
        using var observer = new SessionStore(Database, "work");
        Assert.Equal(0, observer.ReviewLegacyOperations().Total);
        var pending = observer.ReadLibraryItem(entry.Id)!;
        Assert.Equal(LibraryStatus.Applying, pending.Item.Status);
        Assert.Throws<InvalidOperationException>(() => observer.RejectLibraryItem(pending));
        Assert.Single(Directory.GetFiles(_root.FullName, "*.hermes-live-*"));
    }

    [Fact]
    public void InMemoryRegistrationsRetainIndependentLifetimesWithoutDiskState()
    {
        using var memory = new SessionStore(":memory:");
        var mode = memory.SetLibraryMode(memory.GetLibraryMode("memory"), true);
        string id = memory.Create().Id;
        memory.Append(id, new("user", "question"));
        var entry = memory.StageLibraryItem(id, "chat", mode, Notes());
        using var lease = memory.ClaimLibraryItem(memory.ReadLibraryItem(entry.Id)!);
        var worker = Assert.Single(memory.StartWorkers(id, 1));
        Assert.Equal(worker, Assert.Single(memory.Workers(id)));
        Assert.Equal(lease.Item, memory.ReadLibraryItem(entry.Id)!.Item);
        lease.Dispose();
        Assert.Equal(LibraryStatus.Interrupted, memory.ReadLibraryItem(entry.Id)!.Item.Status);
        Assert.True(memory.FinishWorker(id, worker.Id, WorkerStatus.Completed));
        var (session, route) = memory.ReadSideDestination(id);
        using var job = memory.StartSideJob(session, route, SideJobKind.Background, "example");
        Assert.Equal(SideJobStatus.Running, memory.SideJob(id, job.Id)!.Status);
        job.Dispose();
        Assert.Equal(SideJobStatus.Interrupted, memory.SideJob(id, job.Id)!.Status);
    }
}
