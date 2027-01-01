using System.IO.Compression;
using System.Text;
using Hermes.Storage;

namespace Hermes.Backup.Tests;

public sealed partial class BackupTests
{
    [Fact]
    public void FileRecoveryIsNeverCopiedAndCannotBeInjectedDuringRestore()
    {
        var source = Source;
        using (var store = new SessionStore(source.SessionsPath, source.Name))
            store.Append(store.Create("Ordinary history").Id, new("user", "portable"));
        const string metadata = "private-recovery-marker.md";
        const string content = "sensitive retained bytes outside chat history";
        string identifier = Guid.NewGuid().ToString("N");
        string mutation = $"""
            INSERT INTO file_recovery(id,session_id,checkpoint,path,created,retained,workspace_identity,digest,body)
            SELECT '{identifier}',id,lower(hex(randomblob(16))),'{metadata}',created,created,
                lower(hex(randomblob(32))),lower(hex(randomblob(32))),CAST('{content}' AS BLOB) FROM sessions
            """;
        Execute(source.SessionsPath, mutation);
        var plan = ProfileBackup.Preview(source, Archive, Token);
        Assert.Contains(plan.Warnings, warning => warning.Contains("Retained file versions", StringComparison.Ordinal));
        ProfileBackup.Create(plan, Token);
        Assert.Equal(1L, Scalar(source.SessionsPath, "SELECT count(*) FROM file_recovery"));

        string portable = Path.Combine(_root.FullName, "portable.db");
        using (var zip = ZipFile.OpenRead(Archive))
        {
            foreach (var member in zip.Entries)
            {
                using var input = member.Open();
                using var copy = new MemoryStream();
                input.CopyTo(copy);
                byte[] bytes = copy.ToArray();
                foreach (string marker in new[] { identifier, metadata, content })
                {
                    Assert.DoesNotContain(marker, member.FullName);
                    Assert.Equal(-1, bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(marker)));
                }
            }
            zip.GetEntry("conversations.db")!.ExtractToFile(portable);
        }
        Assert.Equal(0L, Scalar(portable, "SELECT count(*) FROM file_recovery"));
        var restored = ProfileBackup.Restore(ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token), Token);
        Assert.Equal(0L, Scalar(restored.SessionsPath, "SELECT count(*) FROM file_recovery"));
        Assert.Equal(1L, Scalar(restored.SessionsPath, "SELECT count(*) FROM sessions"));

        Execute(portable, mutation);
        ReplacePayload("conversations.db", File.ReadAllBytes(portable));
        Assert.Throws<InvalidDataException>(() => ProfileBackup.PreviewRestore(Archive, Restored, "other", Token));
        Assert.False(Directory.Exists(Path.Combine(Restored, "profiles", "other")));
    }
}
