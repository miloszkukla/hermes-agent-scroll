using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Hermes.Routines;
using Hermes.Storage;
using Hermes.Tools;

namespace Hermes.Backup.Tests;

public sealed partial class BackupTests
{
    [Fact]
    public void SkillActivityIsRebuiltOnlyForMatchingGuidesUsingRecognizedFields()
    {
        Write("skills/sample/SKILL.md", SkillCatalog.Template("sample", "Offline", "Sample"));
        Write("skills/old/SKILL.md", SkillCatalog.Template("old", "Offline", "Old"));
        Write("skills/external/SKILL.md", SkillCatalog.Template("external", "Offline", "External"));
        Write("skills/.usage.json", """
            {
              "sample": {
                "created_by":"learn", "source":"profile", "state":"active", "pinned":true,
                "use_count":6, "view_count":3, "patch_count":2, "patch_generation":1,
                "created_at":"2026-01-02T03:04:05.1234567+00:00", "last_activity_at":"2026-03-04T00:00:00Z",
                "last_patched_at":"sensitive-marker", "extra":{"comment":"sensitive-marker"}
              },
              "old":{"state":"archived","use_count":42},
              "external":{"source":"external","use_count":42},
              "hermes-agent":{"source":"bundled","use_count":9,"last_used_at":1700000000},
              "sensitive-marker":{"use_count":8},
              "../outside":{"use_count":9}
            }
            """);
        var plan = ProfileBackup.Preview(Source, Archive, Token);
        Assert.Contains("skills/.usage.json", plan.Files);
        Assert.Equal(3, plan.Skills);
        ProfileBackup.Create(plan, Token);
        using (var zip = ZipFile.OpenRead(Archive))
        {
            using var stream = zip.GetEntry("skills/.usage.json")!.Open();
            using var reader = new StreamReader(stream);
            string json = reader.ReadToEnd();
            Assert.DoesNotContain("sensitive-marker", json);
            Assert.DoesNotContain("extra", json);
            Assert.DoesNotContain("external", json);
            Assert.DoesNotContain("archived", json);
        }
        var copy = ProfileBackup.Restore(ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token), Token);
        using var ledger = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(copy.Home, "skills/.usage.json")));
        var skills = ledger.RootElement;
        Assert.Equal(2, skills.EnumerateObject().Count());
        var record = skills.GetProperty("sample");
        Assert.Equal("learn", record.GetProperty("created_by").GetString());
        Assert.True(record.GetProperty("pinned").GetBoolean());
        Assert.Equal(6, record.GetProperty("use_count").GetInt32());
        Assert.Equal(3, record.GetProperty("view_count").GetInt32());
        Assert.Equal(2, record.GetProperty("patch_count").GetInt32());
        Assert.Equal(1, record.GetProperty("patch_generation").GetInt32());
        Assert.Equal("2026-01-02T03:04:05.1234567+00:00", record.GetProperty("created_at").GetString());
        Assert.Equal("2026-03-04T00:00:00.0000000+00:00", record.GetProperty("last_activity_at").GetString());
        Assert.False(record.TryGetProperty("last_patched_at", out _));
        var bundled = skills.GetProperty("hermes-agent");
        Assert.Equal("bundled", bundled.GetProperty("source").GetString());
        Assert.Equal(9, bundled.GetProperty("use_count").GetInt32());
        Assert.Equal(1700000000, bundled.GetProperty("last_used_at").GetDateTimeOffset().ToUnixTimeSeconds());
    }

    [Fact]
    public void AStaleArchiveCannotAddFreeformFieldsToTheSkillLedger()
    {
        Write("skills/sample/SKILL.md", SkillCatalog.Template("sample", "Offline", "Sample"));
        Write("skills/.usage.json", "{}");
        SaveExample();
        ReplacePayload("skills/.usage.json", Encoding.UTF8.GetBytes("""
            {"sample":{"created_by":"private text","view_count":2,"note":"private text","use_count":-1000}}
            """));
        var copy = ProfileBackup.Restore(ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token), Token);
        var text = File.ReadAllText(Path.Combine(copy.Home, "skills/.usage.json"));
        Assert.DoesNotContain("private text", text);
        using var ledger = JsonDocument.Parse(text);
        Assert.Equal(2, ledger.RootElement.GetProperty("sample").GetProperty("view_count").GetInt32());
        Assert.Equal(0, ledger.RootElement.GetProperty("sample").GetProperty("use_count").GetInt32());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HistoryAndLegacyInboxSurviveWithInFlightRunsStoppedAndMissingChatsUnlinked(bool legacy)
    {
        var source = Source;
        var scheduler = new RoutineScheduler(source.RoutinesPath, (_, run, _) =>
        {
            run.LinkSession(Guid.NewGuid().ToString("N"));
            return Task.FromResult("History item");
        });
        var job = scheduler.Create(new("Offline", "Example", "every 2h"));
        await scheduler.RunNowAsync(job.Id, Token);
        string id = Guid.NewGuid().ToString("N");
        Execute(source.RoutinesPath, $"""
            INSERT INTO routine_runs (id, routine_id, started_at, status, manual, missed_count)
            VALUES ('{id}', '{job.Id}', 638800000000000000, 'Running', 1, 0);
            INSERT INTO routine_inbox (run_id, routine_name) VALUES ('{id}', 'Offline');
            """);
        if (legacy)
            Execute(source.RoutinesPath, "DROP TABLE routine_inbox; PRAGMA user_version=1;");
        SaveExample();
        var copy = ProfileBackup.Restore(ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token), Token);
        var recovered = new RoutineScheduler(copy.RoutinesPath, (_, _) => throw new InvalidOperationException());
        Assert.True(recovered.Get(job.Id)!.Paused);
        var history = recovered.History(job.Id);
        Assert.Equal(2, history.Count);
        var interrupted = Assert.Single(history, run => run.Id == id);
        Assert.Equal(RoutineRunStatus.Interrupted, interrupted.Status);
        Assert.Equal(interrupted.StartedAt, interrupted.FinishedAt);
        Assert.Equal(2, recovered.Inbox().Count);
        Assert.All(recovered.Inbox(), run => Assert.Null(run.SessionId));
        Assert.Contains(recovered.Inbox(), run => run.Output == "History item" && (!legacy || !run.Unread));
    }

    [Fact]
    public void ACommittedDatabaseChangeAfterPreviewInvalidatesTheExport()
    {
        using var store = new SessionStore(Source.SessionsPath, Source.Name);
        var chat = store.Create("Pending");
        var preview = ProfileBackup.Preview(Source, Archive, Token);
        store.Append(chat.Id, new("user", "Additional message"));
        Assert.Throws<InvalidOperationException>(() => ProfileBackup.Create(preview, Token));
        Assert.False(File.Exists(Archive));
    }

    [Fact]
    public void AnOpenWalWriteCannotLeakUncommittedRowsIntoTheBackup()
    {
        var source = Source;
        using var store = new SessionStore(source.SessionsPath, source.Name);
        var chat = store.Create("Committed");
        using var writer = Open(source.SessionsPath);
        using var pending = writer.BeginTransaction();
        using var command = writer.CreateCommand();
        command.Transaction = pending;
        command.CommandText = "UPDATE sessions SET title='Pending' WHERE id=$id";
        command.Parameters.AddWithValue("$id", chat.Id);
        Assert.Equal(1, command.ExecuteNonQuery());
        var preview = ProfileBackup.Preview(source, Archive, Token);
        ProfileBackup.Create(preview, Token);
        pending.Commit();
        Assert.Equal("Pending", store.Get(chat.Id)!.Title);
        var copy = ProfileBackup.Restore(ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token), Token);
        using var db = new SessionStore(copy.SessionsPath, copy.Name);
        Assert.Equal("Committed", db.Get(chat.Id)!.Title);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("invalid")]
    public void ACorruptSkillLedgerDoesNotPublishAPartialArchive(string ledger)
    {
        Write("skills/.usage.json", ledger);
        Assert.Throws<InvalidDataException>(() => ProfileBackup.Preview(Source, Archive, Token));
        Assert.False(File.Exists(Archive));
    }
}
