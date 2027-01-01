using System.Collections;
using System.Security.Cryptography;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed class RecoveryTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("HermesRecovery-");
    private string Database => Path.Combine(_home.FullName, "conversations.db");
    private string Source => Path.Combine(_home.FullName, "snapshot", "state.db");

    public void Dispose() => _home.Delete(true);

    [Fact]
    public void ReplacementWithIdenticalBytesAndTimestampRejectsOldReadsAndWritesAndProtectsNewWal()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows normally locks an open SQLite file against renaming.");
        string id;
        using (var seed = new SessionStore(Database))
            id = seed.Create("Original").Id;
        using var stale = new SessionStore(Database);
        string retired = Database + ".old";
        MoveFamily(Database, retired);
        File.Copy(retired, Database);
        File.SetLastWriteTimeUtc(Database, File.GetLastWriteTimeUtc(retired));
        Assert.Equal(File.ReadAllBytes(retired), File.ReadAllBytes(Database));
        Assert.Throws<IOException>(() => stale.Get(id));
        Assert.Throws<IOException>(() => stale.Append(id, new("user", "Not saved")));

        using (var replacement = new SessionStore(Database))
        {
            replacement.Append(id, new("user", "Replacement"));
            Assert.True(File.Exists(Database + "-wal"));
            stale.Dispose();
            Assert.True(File.Exists(Database + "-wal"));
            Assert.Equal("Replacement", Assert.Single(replacement.Messages(id)).Content);
        }
        using var reopened = new SessionStore(Database);
        Assert.Equal("Replacement", Assert.Single(reopened.Messages(id)).Content);
    }

    [Fact]
    public void AFileMovedDuringTheWriteRollsBackAndCannotReviveTheOldHandle()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows normally locks an open SQLite file against renaming.");
        using var stale = new SessionStore(Database);
        string id = stale.Create().Id;
        stale.Append(id, new("user", "Before"));
        string retired = Database + ".retired";
        var changes = new MidWriteMove(() => File.Move(Database, retired));
        Assert.Throws<IOException>(() => stale.AppendBatch(id, changes));
        Assert.True(File.Exists(retired));
        Assert.False(File.Exists(Database));
        File.Move(retired, Database);
        Assert.Throws<IOException>(() => stale.List());
        stale.Dispose();
        using var opened = new SessionStore(Database);
        Assert.Equal("Before", Assert.Single(opened.Messages(id)).Content);
    }

    private sealed class MidWriteMove(Action move) : IReadOnlyList<ChatMessage>
    {
        public int Count => 1;
        public ChatMessage this[int index]
        {
            get
            {
                move();
                return new("assistant", "Must roll back");
            }
        }

        public IEnumerator<ChatMessage> GetEnumerator() { yield return this[0]; }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static void MoveFamily(string path, string destination)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            if (File.Exists(path + suffix)) File.Move(path + suffix, destination + suffix);
    }

    [Fact]
    public void OrdinaryConcurrentChangesDoNotLookLikeAReplacement()
    {
        using var first = new SessionStore(Database);
        using var second = new SessionStore(Database);
        var id = first.Create().Id;
        second.Append(id, new("user", "Visible"));
        first.SaveDraft(id, "Draft");
        Assert.Equal("Draft", second.Get(id)!.Draft);
        Assert.Equal("Visible", Assert.Single(first.Messages(id)).Content);
    }

    [Fact]
    public void ADetachedWalImportsWithoutCreatingSidecarsOrRevivingWithdrawnRows()
    {
        PrepareWal("""
            INSERT INTO messages VALUES(1,'one','user','original','first',0,1,1,0,NULL,NULL);
            INSERT INTO messages VALUES(2,'one','user','old','carried',0,1,2,0,NULL,NULL);
            INSERT INTO messages VALUES(3,'one','assistant','answer','answer',0,1,3,0,NULL,NULL);
            INSERT INTO messages VALUES(4,'one','assistant','answer copy','answer',0,1,3,0,NULL,NULL);
            INSERT INTO messages VALUES(5,'one','user','rewound','undo',0,1,5,0,NULL,NULL);
            INSERT INTO messages VALUES(6,'one','user',char(0)||'json:invalid','undo',0,0,5,0,NULL,NULL);
            INSERT INTO messages VALUES(7,'one','user','model only','private',1,0,7,0,'{"model_only":true}',NULL);
            INSERT INTO messages VALUES(8,'one','user','handoff','first',1,0,8,1,NULL,NULL);
            INSERT INTO messages VALUES(9,'one','user','repeat','carried',1,0,2,0,NULL,NULL);
            INSERT INTO messages VALUES(10,'one','user','repeat','different',1,0,2,0,NULL,NULL);
            INSERT INTO messages VALUES(11,'one','assistant','withdrawn part','part',0,1,11,0,NULL,NULL);
            INSERT INTO messages VALUES(12,'one','assistant','removed merge','merge',0,0,11,0,NULL,'["part"]');
            """);
        string[] before = Fingerprints();
        Assert.False(File.Exists(Source + "-shm"));
        using var store = new SessionStore(Database);
        var item = Assert.Single(store.ImportHermes(Source));
        Assert.Equal(before, Fingerprints());
        Assert.False(File.Exists(Source + "-shm"));
        Assert.Equal(["original", "repeat", "answer", "repeat"], store.Messages(item.Id).Select(x => x.Content));
        Assert.Equal(["handoff", "repeat", "repeat"], store.ActiveMessages(item.Id).Select(x => x.Content));
        Assert.Empty(store.Search("rewound"));
        Assert.Empty(store.Search("model only"));
        Assert.Empty(store.Search("withdrawn"));
        Assert.DoesNotContain("answer copy", store.ExportJson(item.Id));
        var again = store.ImportJson(store.ExportJson(item.Id));
        Assert.Equal(store.Messages(item.Id).Select(x => x.Content), store.Messages(again.Id).Select(x => x.Content));
        Assert.Equal(store.ActiveMessages(item.Id).Select(x => x.Content), store.ActiveMessages(again.Id).Select(x => x.Content));
    }

    [Fact]
    public void JsonHandlesMultipleGenerationsLegacySlotsReinstatementAndLiveUidCollisions()
    {
        using var store = new SessionStore(Database);
        var item = store.ImportJson("""
            [
              {"role":"user","content":"start","message_uid":"s","active":0,"compacted":1},
              {"role":"user","content":"copy","message_uid":"s","active":0,"compacted":1},
              {"role":"assistant","content":"legacy copy","active":0,"compacted":1,"display_order":4},
              {"role":"assistant","content":"legacy","active":0,"compacted":1,"display_order":4},
              {"role":"assistant","content":"hidden","display_metadata":{"model_only":true}},
              {"role":"user","content":"taken back","message_uid":"a","active":0,"compacted":1},
              {"role":"user","content":"gone","message_uid":"b","active":0,"absorbed_message_uids":["a"]},
              {"role":"user","content":"initial","message_uid":"new","active":0,"compacted":1},
              {"role":"user","content":"undone","message_uid":"new","active":0},
              {"role":"user","content":"reinstated","message_uid":"new"},
              {"role":"user","content":"repeat","message_uid":"same"},
              {"role":"user","content":"repeat","message_uid":"same"}
            ]
            """);
        Assert.Equal(["start", "legacy", "reinstated", "repeat", "repeat"], store.Messages(item.Id).Select(x => x.Content));
        Assert.Equal(["reinstated", "repeat", "repeat"], store.ActiveMessages(item.Id).Select(x => x.Content));
    }

    [Fact]
    public void LiveRowsRetainReplayOrderAndFirstOccurrenceTimesWithoutGuessingFromOldSlots()
    {
        using var store = new SessionStore(Database);
        var item = store.ImportJson("""
            [
              {"role":"user","content":"again","active":0,"compacted":1,"display_order":1},
              {"role":"user","content":"again","active":0,"compacted":1,"display_order":1},
              {"role":"assistant","content":"earlier copy","message_uid":"carried","timestamp":12,"active":0,"compacted":1},
              {"role":"user","content":"before"},
              {"role":"user","content":"summary","_compressed_summary":true},
              {"role":"assistant","content":"later copy","message_uid":"carried","timestamp":24}
            ]
            """);
        Assert.Equal(["again", "again", "before", "later copy"], store.Messages(item.Id).Select(x => x.Content));
        var replay = store.ActiveMessages(item.Id);
        Assert.Equal(["before", "summary", "later copy"], replay.Select(x => x.Content));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(12), replay[^1].Timestamp);
    }

    [Fact]
    public void ProjectedReadingAcrossPagesPreservesOrderAndAtomicFailure()
    {
        PrepareWal("""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<300)
            INSERT INTO messages SELECT i,'one','user','turn '||i,'turn'||i,1,0,i,0,NULL,NULL FROM n;
            INSERT INTO sessions VALUES('bad',2);
            INSERT INTO messages VALUES(301,'bad','unsupported','private marker','later',1,0,301,0,NULL,NULL);
            """);
        string[] before = Fingerprints();
        using var store = new SessionStore(Database);
        var error = Assert.Throws<InvalidDataException>(() => store.ImportHermes(Source));
        Assert.Contains("conversation 2, message row 301", error.Message);
        Assert.DoesNotContain("private marker", error.ToString());
        Assert.Empty(store.List());
        var item = Assert.Single(store.ImportHermes(Source, "one"));
        Assert.Equal(Enumerable.Range(1, 300).Select(n => $"turn {n}"), store.Messages(item.Id).Select(x => x.Content));
        Assert.Equal(before, Fingerprints());
    }

    [Fact]
    public void RollbackJournalAndLinkedWalFailWithoutModifyingSourceOrDestination()
    {
        PrepareWal("");
        using var store = new SessionStore(Database);
        File.WriteAllText(Source + "-journal", "active");
        string[] before = Fingerprints();
        Assert.Throws<IOException>(() => store.ImportHermes(Source));
        Assert.Equal(before, Fingerprints());
        Assert.Empty(store.List());
        if (OperatingSystem.IsWindows()) return;
        File.Delete(Source + "-journal");
        File.Move(Source + "-wal", Source + ".other");
        File.CreateSymbolicLink(Source + "-wal", Source + ".other");
        Assert.Throws<IOException>(() => store.ImportHermes(Source));
        Assert.Empty(store.List());
    }

    private void PrepareWal(string rows)
    {
        _home.CreateSubdirectory("snapshot");
        string seed = Path.Combine(_home.FullName, "seed.db");
        using var db = new SqliteConnection($"Data Source={seed};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA wal_autocheckpoint=0;
            CREATE TABLE sessions(id TEXT PRIMARY KEY, started_at REAL);
            INSERT INTO sessions VALUES('one',1);
            CREATE TABLE messages(id INTEGER PRIMARY KEY, session_id TEXT, role TEXT, content TEXT,
                message_uid TEXT, active INTEGER, compacted INTEGER, display_order INTEGER,
                _compressed_summary INTEGER, display_metadata TEXT, absorbed_message_uids TEXT);
            """ + rows;
        command.ExecuteNonQuery();
        File.Copy(seed, Source);
        File.Copy(seed + "-wal", Source + "-wal");
    }

    private string[] Fingerprints() => Directory.EnumerateFiles(Path.GetDirectoryName(Source)!)
        .Order().Select(file => file + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))).ToArray();
}
