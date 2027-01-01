using System.IO.Compression;
using System.Text;
using Hermes.Application;
using Hermes.Storage;

namespace Hermes.Backup.Tests;

public sealed partial class BackupTests
{
    private static object? Scalar(string path, string sql)
    {
        using var db = Open(path);
        using var query = db.CreateCommand();
        query.CommandText = sql;
        return query.ExecuteScalar();
    }

    private static void AssertPortableDatabase(string path)
    {
        Assert.True(File.Exists(path));
        Assert.False(File.Exists(path + ".hermes-retention"));
        Assert.Equal(3L, Scalar(path, "PRAGMA user_version"));
        foreach (string table in new[] { "retention_database", "retention_origins", "retention_policies" })
            Assert.Equal(0L, Scalar(path, $"SELECT COUNT(*) FROM {table}"));
    }

    // Reconstruct the native v2 schema from our own fresh snapshot, before
    // substituting the older conversation payload into a signed-off test ZIP.
    private static void RemoveRetentionSchema(string path)
    {
        string ddl = Assert.IsType<string>(Scalar(path, """
            SELECT group_concat(printf('DROP %s "%w";',type,name),' ') FROM
                (SELECT type,name FROM sqlite_schema WHERE name GLOB 'retention_*'
                ORDER BY CASE type WHEN 'trigger' THEN 0 WHEN 'index' THEN 1 ELSE 2 END)
            """));
        Execute(path, ddl + " PRAGMA user_version=2;");
        Assert.Equal(0L, Scalar(path, "SELECT COUNT(*) FROM sqlite_schema WHERE name GLOB 'retention_*'"));
    }

    [Fact]
    public void ApprovedPolicyPhysicalOwnerAndArchivedOriginStayOnlyInTheOriginalProfile()
    {
        var source = Source;
        source.Save(new Preferences());
        using var host = new AgentHost(source);
        var retention = host.Retention;
        var active = retention.Apply(retention.Review("on", Token), Token);
        Assert.True(active.Enabled);
        Assert.NotNull(active.ActivatedAt);
        var chat = host.Sessions.NewInteractive("Keep this history");
        host.Store.Append(chat.Id, new("user", "private archived question"));
        host.ArchiveInteractiveChat(chat.Id, true);

        string path = source.SessionsPath;
        string token = Assert.IsType<string>(Scalar(path, "SELECT token FROM retention_database"));
        string policy = Assert.IsType<string>(Scalar(path, "SELECT policy FROM retention_policies"));
        Assert.True(File.Exists(path + ".hermes-retention"));
        Assert.Equal(1L, Scalar(path, "SELECT COUNT(*) FROM retention_origins WHERE archived_at IS NOT NULL"));

        var plan = ProfileBackup.Preview(source, Archive, Token);
        Assert.Contains(plan.Warnings, warning => warning.Contains("retention", StringComparison.Ordinal));
        ProfileBackup.Create(plan, Token);
        string raw = Path.Combine(_root.FullName, "portable.db");
        using (var zip = ZipFile.OpenRead(Archive))
        {
            Assert.DoesNotContain(zip.Entries, x => x.FullName.Contains("retention", StringComparison.OrdinalIgnoreCase));
            zip.GetEntry("conversations.db")!.ExtractToFile(raw);
        }
        byte[] bytes = File.ReadAllBytes(raw);
        Assert.Equal(-1, bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(token)));
        Assert.Equal(-1, bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(policy)));
        AssertPortableDatabase(raw);

        // Even the original profile name cannot transfer an activation or lease.
        var restore = ProfileBackup.PreviewRestore(Archive, Restored, source.Name, Token);
        var copy = ProfileBackup.Restore(restore, Token);
        AssertPortableDatabase(copy.SessionsPath);
        Assert.False(Directory.Exists(Path.Combine(copy.Home, "leases")));
        using (var recovered = new AgentHost(copy))
        {
            var status = recovered.Retention.Status(Token);
            Assert.False(status.Enabled);
            Assert.Null(status.ActivatedAt);
            Assert.Equal(RetentionChoice.Undecided, status.Choice);
            Assert.Throws<InvalidOperationException>(() => recovered.Retention.Review("on", Token));
            Assert.True(recovered.Store.Get(chat.Id)!.Archived);
            Assert.Equal("private archived question", Assert.Single(recovered.Store.Messages(chat.Id)).Content);
            recovered.ArchiveInteractiveChat(chat.Id, false);
            recovered.ArchiveInteractiveChat(chat.Id, true);
            AssertPortableDatabase(copy.SessionsPath);
        }
        AssertPortableDatabase(copy.SessionsPath);
        Assert.True(retention.Status(Token).Enabled);
        Assert.Equal(token, Scalar(path, "SELECT token FROM retention_database"));
        Assert.Equal(policy, Scalar(path, "SELECT policy FROM retention_policies"));
        Assert.True(host.Store.Get(chat.Id)!.Archived);
    }

    [Theory]
    [InlineData("INSERT INTO retention_database VALUES(1,'local',lower(hex(randomblob(16))),'proof')")]
    [InlineData("INSERT INTO retention_policies VALUES('example','{}',1)")]
    [InlineData("INSERT INTO retention_policies VALUES('other','invalid',1); PRAGMA user_version=2")]
    [InlineData("INSERT INTO retention_origins(session_id,profile,created,database_key,origin) SELECT id,profile,created,'owner','local-interactive' FROM sessions")]
    [InlineData("DROP TABLE retention_policies")]
    [InlineData("DROP TRIGGER retention_session_change")]
    [InlineData("PRAGMA user_version=4")]
    public void ReplacingTheManifestCannotInsertRetentionRightsOrRemoveRequiredSchema(string mutation)
    {
        var source = Source;
        using (var store = new SessionStore(source.SessionsPath, source.Name)) store.Create("History");
        SaveExample();
        string raw = Path.Combine(_root.FullName, "changed.db");
        using (var zip = ZipFile.OpenRead(Archive))
            zip.GetEntry("conversations.db")!.ExtractToFile(raw);
        Execute(raw, mutation);
        ReplacePayload("conversations.db", File.ReadAllBytes(raw));
        Assert.Throws<InvalidDataException>(() => ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token));
        Assert.False(Directory.Exists(Restored));
    }

    [Fact]
    public void NativeV2SourceIsReadOnlyAndProducesAnUnownedCurrentSnapshot()
    {
        var source = Source;
        string path = source.SessionsPath;
        using (var store = new SessionStore(path, source.Name))
            store.Append(store.Create("History").Id, new("user", "portable"));
        RemoveRetentionSchema(path);
        File.Delete(path + ".hermes-retention");
        SaveExample();
        Assert.Equal(2L, Scalar(path, "PRAGMA user_version"));
        Assert.False(File.Exists(path + ".hermes-retention"));
        var copy = ProfileBackup.Restore(ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token), Token);
        AssertPortableDatabase(copy.SessionsPath);
        using var restored = new SessionStore(copy.SessionsPath, copy.Name);
        Assert.Equal("portable", Assert.Single(restored.Messages(Assert.Single(restored.List()).Id)).Content);
    }
}
