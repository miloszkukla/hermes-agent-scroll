using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Hermes.Application;
using Hermes.Board;
using Hermes.Core;
using Hermes.Routines;
using Hermes.Storage;
using Hermes.Tools;
using Microsoft.Data.Sqlite;

namespace Hermes.Backup.Tests;

public sealed partial class BackupTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesBackupTests-");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private string Archive => Path.Combine(_root.FullName, "example.zip");
    private string Restored => Path.Combine(_root.FullName, "restored");
    private Profile Source => new(Path.Combine(_root.FullName, "original"), "example");
    public void Dispose() => _root.Delete(true);

    [Fact]
    public void ApiHistoryRestoresAsPrivateWithoutListenerConfigurationOrMachineAddresses()
    {
        var source = Source;
        using var store = new SessionStore(source.SessionsPath, source.Name);
        var shared = store.Create("Public build", apiManaged: true);
        store.Append(shared.Id, new("user", "Build status"));
        source.Save(new Preferences
        {
            Model = "local-model",
            Fallbacks = new(new(Runtime.ProviderKind.Responses, "https://alternate.example/v1", "standby")),
            ToolSearch = true
        });
        Write("api-sessions.db", "isolated authority");
        Write("desktop-api.json", "listener data");
        Write("gateway-addresses.json", "private addresses");
        Write("pricing.json", "private pricing");
        var plan = ProfileBackup.Preview(source, Archive, Token);
        ProfileBackup.Create(plan, Token);
        var copy = ProfileBackup.Restore(ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token), Token);
        using var restored = new SessionStore(copy.SessionsPath, copy.Name);
        var row = Assert.Single(restored.List());
        Assert.False(row.ApiManaged);
        Assert.Equal("Build status", Assert.Single(restored.Messages(row.Id)).Content);
        restored.SaveDraft(row.Id, "Private response");
        Assert.Empty(store.Get(shared.Id)!.Draft);
        Assert.True(store.Get(shared.Id)!.ApiManaged);
        foreach (var name in new[] { "desktop-api.json", "api-sessions.db", "gateway-addresses.json", "pricing.json" })
            Assert.False(File.Exists(Path.Combine(copy.Home, name)));
        Assert.Null(copy.Load().Fallbacks);
        Assert.False(copy.Load().ToolSearch);
    }

    private string Write(string relative, string data)
    {
        string path = Path.Combine(Source.Home, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, data);
        return path;
    }

    private static SqliteConnection Open(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    private static void Execute(string path, string sql)
    {
        using var db = Open(path);
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private void SaveExample()
    {
        Source.SaveIdentity("synthetic example", null);
        ProfileBackup.Create(ProfileBackup.Preview(Source, Archive, Token), Token);
    }

    [Fact]
    public async Task RoundTripPreservesWalChatsBranchesDraftsUsageProjectsAndHeldQueuesAcrossProfileRename()
    {
        var profile = Source;
        profile.Save(new Preferences
        {
            Model = "local-example", Workspace = _root.FullName, Access = AccessMode.Ask, AutoReview = true,
            Instructions = "Example behavior", GatewayExecutable = "example", LastSession = "abc"
        });
        profile.SaveIdentity("Example identity", null);
        Write("draft.md", "Scratchpad");
        Write("memories/USER.md", "User preference");
        Write("memories/MEMORY.md", "Example note\n§\nOther note");
        string guide = SkillCatalog.Template("sample", "Offline fixture", "Only a guide");
        Write("skills/notes/sample/SKILL.md", guide);
        using var current = new SessionStore(profile.SessionsPath, profile.Name);
        var project = current.CreateProject("Notebook", [new(_root.FullName, "Example")]);
        var chat = current.Create("Demo", _root.FullName, "local-example");
        current.AppendBatch(chat.Id, [new("system", "Private"), new("user", "Question"), new("assistant", "Answer")]);
        current.Pin(chat.Id, true);
        current.AddUsage(chat.Id, 53, 14, "local-example", 2);
        current.SaveDraft(chat.Id, "An unsent draft");
        var queued = current.EnqueueInput(chat.Id, "Queued for later", [new ChatAttachment("guide", "text/plain", "aGk=")]);
        var branch = current.Branch(chat.Id);
        current.Archive(branch.Id, true);
        var board = new BoardStore(profile.Home);
        var parent = board.Create("Review");
        var child = board.Create("Follow up", parents: [parent.Id]);
        var scheduler = new RoutineScheduler(profile.RoutinesPath, (_, run, _) =>
        {
            run.LinkSession(chat.Id);
            return Task.FromResult("Synthetic result");
        });
        var job = scheduler.Create(new("Summary", "Summarize", "every 2h", Workspace: _root.FullName,
            Delivery: new ReportTarget("fixture", new string('a', 64))));
        await scheduler.RunNowAsync(job.Id, Token);
        Assert.True(new FileInfo(profile.SessionsPath + "-wal").Length > 0);
        var preview = ProfileBackup.Preview(profile, Archive, Token);
        Assert.False(File.Exists(Archive));
        Assert.False(preview.IsRestore);
        Assert.Equal(2, preview.Sessions);
        Assert.Equal(1, preview.Projects);
        Assert.Equal(1, preview.QueuedInputs);
        Assert.Equal(2, preview.Tasks);
        Assert.Equal(1, preview.Routines);
        Assert.Equal(1, preview.Skills);
        Assert.Equal(Archive, ProfileBackup.Create(preview, Token));
        Assert.False(scheduler.Get(job.Id)!.Paused);
        Assert.NotNull(scheduler.Get(job.Id)!.Draft.Delivery);
        Assert.DoesNotContain(preview.Files, file => file.EndsWith("-wal") || file.EndsWith("-shm"));
        var plan = ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token);
        Assert.True(plan.IsRestore);
        Assert.Equal("example", plan.SourceProfile);
        Assert.Equal("copy", plan.DestinationProfile);
        Assert.False(Directory.Exists(Restored));
        var restored = ProfileBackup.Restore(plan, Token);
        Assert.Equal(plan.DestinationHome, restored.Home);
        Assert.Equal("Example identity", restored.ReadIdentity());
        Assert.Equal("Scratchpad", restored.ReadDraft());
        Assert.Equal(["Example note", "Other note"], new MemoryStore(restored.Home).Read("memory"));
        Assert.Equal(guide, File.ReadAllText(Path.Combine(restored.Home, "skills/notes/sample/SKILL.md")));
        var settings = restored.Load();
        Assert.Equal("Example behavior", settings.Instructions);
        Assert.Equal("local-example", settings.Model);
        Assert.Equal(AccessMode.Chat, settings.Access);
        Assert.Null(settings.Workspace);
        Assert.Null(settings.LastSession);
        Assert.Null(settings.GatewayExecutable);
        Assert.False(settings.ReadProjectFiles);
        Assert.False(settings.CatchUpMissed);
        Assert.False(settings.AutoReview);
        using var copy = new SessionStore(restored.SessionsPath, restored.Name);
        Assert.Equal(current.Get(chat.Id), copy.Get(chat.Id));
        Assert.Equal(current.Messages(chat.Id), copy.Messages(chat.Id));
        Assert.Equal(current.Get(branch.Id), copy.Get(branch.Id));
        Assert.Equal(chat.Id, Assert.Single(copy.BrowseProject(project.Id, "Answer")).Id);
        Assert.Equal("Example", copy.GetProject(project.Slug)!.Folders[0].Label);
        Assert.Equal(2, Assert.Single(copy.Usage().Sessions, s => s.Id == chat.Id).Totals.CachedTokens);
        Assert.Equal("Queued for later", copy.QueuedMessage(chat.Id, queued.Id).Content);
        Assert.Equal("aGk=", Assert.Single(copy.QueuedMessage(chat.Id, queued.Id).Attachments!).DataBase64);
        Assert.Equal(parent.Id, Assert.Single(new BoardStore(restored.Home).Details(child.Id).Parents).Id);
        int executions = 0;
        var restoredScheduler = new RoutineScheduler(restored.RoutinesPath, (_, _) =>
        {
            executions++;
            return Task.FromResult("not expected");
        });
        var restoredJob = restoredScheduler.Get(job.Id)!;
        Assert.True(restoredJob.Paused);
        Assert.False(restoredJob.Draft.CatchUp);
        Assert.Null(restoredJob.Draft.Workspace);
        Assert.Null(restoredJob.Draft.Delivery);
        Assert.Equal("Synthetic result", Assert.Single(restoredScheduler.History(job.Id)).Output);
        Assert.Equal(chat.Id, Assert.Single(restoredScheduler.Inbox()).SessionId);
        Execute(restored.RoutinesPath, "UPDATE routines SET next_at=1");
        Assert.Equal(0, await restoredScheduler.TickAsync(Token));
        Assert.Equal(0, executions);
        Assert.Throws<InvalidOperationException>(() => ProfileBackup.Restore(plan, Token));
    }

    [Fact]
    public void BackupContainsOnlyTheSelectedProfilesLiveRowsAndNoAccountOrExecutableFiles()
    {
        var source = Source;
        source.Save(new Preferences
        {
            BaseUrl = "https://private.example.test/v1", Model = "internal", KeyVariable = "SYNTHETIC_SPECIAL_TOKEN",
            GatewayExecutable = "untrusted", GatewayProfile = "remote"
        });
        using var db = new SessionStore(source.SessionsPath, source.Name);
        using var other = new SessionStore(source.SessionsPath, "different");
        db.Create("keep this");
        var old = db.Create("deleted-marker");
        db.Append(old.Id, new("user", "deleted-marker-secret"));
        db.Delete(old.Id);
        other.Create("foreign-profile-marker");
        other.CreateProject("foreign-project-marker");
        foreach (string path in new[] { ".env", "credentials.json", "auth.json", "messaging.db", "mcp.json",
            "skills/notes/sample/scripts/run.sh", "logs/diagnostics.md", "messaging/profiles/route/SOUL.md" })
            Write(path, "sensitive-marker");
        var preview = ProfileBackup.Preview(source, Archive, Token);
        Assert.Equal(1, preview.Sessions);
        Assert.Equal(0, preview.Projects);
        Assert.Equal(["settings.json", "conversations.db"], preview.Files);
        Assert.Contains(preview.Warnings, warning => warning.Contains("custom endpoint"));
        string json = JsonSerializer.Serialize(preview);
        Assert.DoesNotContain("private.example.test", json);
        Assert.DoesNotContain("keep this", json);
        ProfileBackup.Create(preview, Token);
        using var zip = ZipFile.OpenRead(Archive);
        Assert.Equal(3, zip.Entries.Count);
        foreach (var item in zip.Entries)
        {
            using var stream = item.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            string raw = Encoding.UTF8.GetString(buffer.ToArray());
            Assert.DoesNotContain("private.example.test", raw);
            Assert.DoesNotContain("SYNTHETIC_SPECIAL_TOKEN", raw);
            Assert.DoesNotContain("untrusted", raw);
            Assert.DoesNotContain("deleted-marker", raw);
            Assert.DoesNotContain("foreign-profile-marker", raw);
            Assert.DoesNotContain("foreign-project-marker", raw);
            Assert.DoesNotContain("sensitive-marker", raw);
        }
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Archive));
    }
}
