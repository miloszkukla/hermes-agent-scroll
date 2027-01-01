using System.IO.Compression;
using Hermes.Storage;

namespace Hermes.Backup.Tests;

public sealed partial class BackupTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadStateStaysOnItsOriginalProfileAndOlderArchivesStillOpen(bool older)
    {
        var source = Source;
        using var store = new SessionStore(source.SessionsPath, source.Name);
        var id = store.Create("Project notes").Id;
        var reply = store.Append(id, new("assistant", "Status"));
        SaveExample();
        string raw = Path.Combine(_root.FullName, "portable.db");
        using (var zip = ZipFile.OpenRead(Archive))
            zip.GetEntry("conversations.db")!.ExtractToFile(raw);
        Assert.Equal(0L, Scalar(raw, "SELECT COUNT(*) FROM unread_completions"));
        if (older)
        {
            Execute(raw, "DROP TRIGGER drop_archived_completion; DROP TRIGGER drop_shared_completion; DROP TABLE unread_completions;");
            ReplacePayload("conversations.db", File.ReadAllBytes(raw));
        }
        var copy = ProfileBackup.Restore(ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token), Token);
        using var restored = new SessionStore(copy.SessionsPath, copy.Name);
        Assert.Equal("Status", Assert.Single(restored.Messages(id)).Content);
        Assert.Null(restored.UnreadCompletion(id));
        Assert.Equal(reply.Sequence, store.UnreadCompletion(id));
        var fresh = restored.Append(id, new("assistant", "Next answer"));
        Assert.Equal(fresh.Sequence, restored.UnreadCompletion(id));
    }
}
