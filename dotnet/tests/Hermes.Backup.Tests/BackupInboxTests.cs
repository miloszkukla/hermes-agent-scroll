using System.IO.Compression;
using Hermes.Storage;

namespace Hermes.Backup.Tests;

public sealed partial class BackupTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void OlderConversationArchivesRestoreWithoutLegacyOwnershipOrRetention(int version)
    {
        var source = Source;
        using (var store = new SessionStore(source.SessionsPath, source.Name))
            store.Append(store.Create("History").Id, new("user", "portable history"));
        SaveExample();
        string raw = Path.Combine(_root.FullName, $"v{version}.db");
        using (var zip = ZipFile.OpenRead(Archive))
            zip.GetEntry("conversations.db")!.ExtractToFile(raw);
        RemoveRetentionSchema(raw);
        if (version == 1) Execute(raw, """
            DROP TRIGGER lifetime_worker_start; DROP TRIGGER lifetime_worker_end;
            DROP TRIGGER lifetime_side_start; DROP TRIGGER lifetime_side_end;
            DROP TRIGGER lifetime_execution_start; DROP TRIGGER lifetime_execution_end;
            DROP TRIGGER lifetime_library_claim;
            DROP INDEX worker_owner; DROP INDEX side_owner; DROP INDEX side_ticket;
            DROP INDEX execution_ticket; DROP INDEX library_ticket;
            DROP TABLE legacy_lifetimes; DROP TABLE lifetime_markers;
            PRAGMA user_version=1;
            """);
        ReplacePayload("conversations.db", File.ReadAllBytes(raw));
        var copy = ProfileBackup.Restore(ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token), Token);
        using var restored = new SessionStore(copy.SessionsPath, copy.Name);
        Assert.Equal("portable history", Assert.Single(restored.Messages(Assert.Single(restored.List()).Id)).Content);
        Assert.Equal(0, restored.ReviewLegacyOperations().Total);
        AssertPortableDatabase(copy.SessionsPath);
    }

    [Fact]
    public void OperationMarkersAndLegacyRecoveryMetadataStayInTheSourceProfile()
    {
        var source = Source;
        using var store = new SessionStore(source.SessionsPath, source.Name);
        var parent = store.Create("Work");
        store.Append(parent.Id, new("user", "portable"));
        string token = Guid.NewGuid().ToString("N");
        string marker = source.SessionsPath + ".hermes-live-" + token;
        File.WriteAllBytes(marker, "local-marker-only"u8.ToArray());
        Execute(source.SessionsPath, $"""
            INSERT INTO lifetime_markers(token,kind,stamp) VALUES('{token}',0,'local-marker-only');
            INSERT INTO legacy_lifetimes(kind,profile,parent,item,owner,ticket)
                SELECT 0,profile,id,'legacy-record-only','{token}','' FROM sessions;
            """);
        SaveExample();
        string raw = Path.Combine(_root.FullName, "portable.db");
        using (var zip = ZipFile.OpenRead(Archive))
        {
            Assert.DoesNotContain(zip.Entries, entry => entry.FullName.Contains("hermes-live-", StringComparison.Ordinal));
            zip.GetEntry("conversations.db")!.ExtractToFile(raw);
        }
        var bytes = File.ReadAllBytes(raw);
        Assert.Equal(-1, bytes.AsSpan().IndexOf("local-marker-only"u8));
        Assert.Equal(-1, bytes.AsSpan().IndexOf("legacy-record-only"u8));
        var copy = ProfileBackup.Restore(ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token), Token);
        using var restored = new SessionStore(copy.SessionsPath, copy.Name);
        Assert.Equal(0, restored.ReviewLegacyOperations().Total);
        Assert.Equal("portable", Assert.Single(restored.Messages(parent.Id)).Content);
        Assert.Equal("local-marker-only"u8.ToArray(), File.ReadAllBytes(marker));
    }

    [Fact]
    public void WriteInboxSettingsPlansAndReceiptsNeverEnterPortableSnapshots()
    {
        var source = Source;
        using var store = new SessionStore(source.SessionsPath, source.Name);
        var parent = store.Create("Work");
        store.Append(parent.Id, new("user", "visible dialogue"));
        Execute(source.SessionsPath, """
            INSERT INTO library_modes(profile,area,enabled,revision) SELECT profile,'memory',1,1 FROM sessions;
            INSERT INTO library_inbox(id,profile,session_id,area,origin,status,created,updated,payload,checksum,ticket)
                SELECT lower(hex(randomblob(16))),profile,id,'memory','chat',value,1,1,
                    CASE WHEN value<3 THEN cast('journal-only-marker' AS BLOB) END,
                    CASE WHEN value<3 THEN zeroblob(32) END,
                    CASE WHEN value=1 THEN lower(hex(randomblob(16))) END
                FROM sessions CROSS JOIN (SELECT column1 AS value FROM (VALUES(0),(1),(2),(3),(4),(5),(6)));
            """);
        var plan = ProfileBackup.Preview(source, Archive, Token);
        Assert.Contains(plan.Warnings, warning => warning.Contains("write inbox"));
        ProfileBackup.Create(plan, Token);
        var staged = Path.Combine(_root.FullName, "inspect.db");
        using (var zip = ZipFile.OpenRead(Archive))
            zip.GetEntry("conversations.db")!.ExtractToFile(staged);
        Assert.Equal(-1, File.ReadAllBytes(staged).AsSpan().IndexOf("journal-only-marker"u8));
        Assert.Equal(0, Rows(staged));
        var restored = ProfileBackup.Restore(ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token), Token);
        Assert.Equal(0, Rows(restored.SessionsPath));
        Assert.Equal(8, Rows(source.SessionsPath));
        using var copy = new SessionStore(restored.SessionsPath, restored.Name);
        Assert.Equal("visible dialogue", Assert.Single(copy.Messages(parent.Id)).Content);

        static long Rows(string path)
        {
            using var db = Open(path);
            using var query = db.CreateCommand();
            query.CommandText = "SELECT (SELECT count(*) FROM library_modes)+(SELECT count(*) FROM library_inbox)";
            return (long)query.ExecuteScalar()!;
        }
    }
}
