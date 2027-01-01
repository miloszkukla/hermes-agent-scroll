using Hermes.Application;
using Hermes.Storage;

namespace Hermes.Backup.Tests;

public sealed partial class BackupTests
{
    private string InterruptedSource()
    {
        var source = Source;
        source.Save(new Preferences());
        using var store = new SessionStore(source.SessionsPath, source.Name);
        var chat = store.Create("shared", apiManaged: true);
        var rows = store.AppendBatch(chat.Id, [new("user", "lost"), new("assistant", "interim")]);
        Execute(source.SessionsPath, $"""
            UPDATE messages SET active=0 WHERE session_id='{chat.Id}';
            INSERT INTO interrupted_messages VALUES({rows[0].Sequence},1),({rows[1].Sequence},0);
            INSERT INTO api_discard_proofs VALUES('{chat.Id}',1,'{new string('A', 64)}','interrupted',
                {rows[0].Sequence},{rows[1].Sequence},0,2);
            """);
        store.Append(chat.Id, new("user", "subsequent"));
        return chat.Id;
    }

    [Fact]
    public void RestoredPrivateChatRetainsInterruptionMarkersWithoutAnExecutableOwner()
    {
        var id = InterruptedSource();
        ProfileBackup.Create(ProfileBackup.Preview(Source, Archive, Token), Token);
        var copy = ProfileBackup.Restore(ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token), Token);
        Assert.Equal(2L, Scalar(copy.SessionsPath, "SELECT COUNT(*) FROM interrupted_messages"));
        Assert.Equal(0L, Scalar(copy.SessionsPath, "SELECT COUNT(*) FROM api_discard_proofs"));
        Assert.Equal(0L, Scalar(copy.SessionsPath, "SELECT COUNT(*) FROM api_managed"));
        using var store = new SessionStore(copy.SessionsPath, copy.Name);
        Assert.Equal(["lost", "interim", "subsequent"], store.Messages(id).Select(row => row.Content));
        Assert.Equal("subsequent", Assert.Single(store.ActiveMessages(id)).Content);
        var branch = store.Branch(id);
        Assert.Equal("subsequent", Assert.Single(store.ActiveMessages(branch.Id)).Content);
        Assert.Equal(1, store.PromptHistory(branch.Id, token: Token).Total);
    }

    [Fact]
    public void ReactivatedInterruptionCannotEnterAPortableProfile()
    {
        InterruptedSource();
        Execute(Source.SessionsPath, """
            DROP TRIGGER interrupted_protect;
            UPDATE messages SET active=1 WHERE id IN (SELECT message_id FROM interrupted_messages);
            """);
        Assert.Throws<InvalidDataException>(() =>
            ProfileBackup.Create(ProfileBackup.Preview(Source, Archive, Token), Token));
        Assert.False(File.Exists(Archive));
        Assert.Throws<InvalidDataException>(() => new SessionStore(Source.SessionsPath, Source.Name));
    }
}
