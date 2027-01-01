using System.IO.Compression;
using Hermes.Storage;

namespace Hermes.Backup.Tests;

public sealed partial class BackupTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReactionsAndPreferenceStayOutOfPortableArchivesAndEarlierBackupsStillRestore(bool legacy)
    {
        var source = Source;
        using var store = new SessionStore(source.SessionsPath, source.Name);
        var id = store.Create("Project notes").Id;
        var reply = store.Append(id, new("assistant", "Status"));
        store.SetReactionMode(store.ReadReactionMode(), true);
        store.SetReaction(Assert.Single(store.ReadReactions(id, [reply])).Value, "👍");
        SaveExample();
        string raw = Path.Combine(_root.FullName, "portable.db");
        using (var zip = ZipFile.OpenRead(Archive))
            zip.GetEntry("conversations.db")!.ExtractToFile(raw);
        Assert.Equal(0L, Scalar(raw, "SELECT COUNT(*) FROM message_reactions"));
        Assert.Equal(0L, Scalar(raw, "SELECT COUNT(*) FROM reaction_preferences"));
        if (legacy)
        {
            Execute(raw, """
                DROP TRIGGER drop_replaced_reaction;
                DROP TRIGGER drop_shared_reactions;
                DROP TABLE message_reactions;
                DROP TABLE reaction_preferences;
                """);
            ReplacePayload("conversations.db", File.ReadAllBytes(raw));
        }
        var copy = ProfileBackup.Restore(ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token), Token);
        using var restored = new SessionStore(copy.SessionsPath, copy.Name);
        var answer = restored.Message(id, reply.Sequence)!;
        Assert.Equal("Status", answer.Content);
        Assert.False(restored.ReadReactionMode().Enabled);
        Assert.Null(Assert.Single(restored.ReadReactions(id, [answer])).Value.Emoji);
        Assert.Equal("👍", Assert.Single(store.ReadReactions(id, [reply])).Value.Emoji);
    }
}
