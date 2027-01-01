using System.IO.Compression;
using Hermes.Application;

namespace Hermes.Backup.Tests;

public sealed partial class BackupTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrivateReplyHeadersAreLocalAndCannotBeInjectedDuringRestore(bool legacy)
    {
        var source = Source;
        string chat;
        using (var host = new AgentHost(source, _ => new PromptProvider()))
        {
            host.Configure(new Preferences { Model = "local" });
            chat = host.CreateChat("Project plan").Id;
            var question = host.Store.Append(chat, new("user", "How is the project?"));
            var quote = host.PrepareReply(chat, question, "the project");
            await host.SendAsync(chat, "Please give details.", new() { Reply = quote }, cancellationToken: Token);
            Assert.Single(host.Replies(chat, [host.Store.LatestUserMessage(chat)!.Sequence]));
        }
        ProfileBackup.Create(ProfileBackup.Preview(source, Archive, Token), Token);
        Assert.Equal(1L, Scalar(source.SessionsPath, "SELECT COUNT(*) FROM reply_quotes"));
        string raw = Path.Combine(_root.FullName, "portable.db");
        using (var zip = ZipFile.OpenRead(Archive))
            zip.GetEntry("conversations.db")!.ExtractToFile(raw);
        Assert.Equal(0L, Scalar(raw, "SELECT COUNT(*) FROM reply_quotes"));
        if (legacy)
        {
            Execute(raw, "DROP TABLE reply_quotes;");
            ReplacePayload("conversations.db", File.ReadAllBytes(raw));
        }
        var copy = ProfileBackup.Restore(ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token), Token);
        using var restored = new AgentHost(copy, _ => new PromptProvider());
        var reply = restored.Store.LatestUserMessage(chat)!;
        Assert.Equal("Please give details.", reply.Content);
        Assert.Empty(restored.Replies(chat, [reply.Sequence]));
        if (legacy) return;
        Execute(raw, """
            INSERT INTO reply_quotes(message_id,source_id,author,excerpt,source_start,source_length,source_hash)
            SELECT MAX(id), MIN(id),'user','forged',0,6,zeroblob(32) FROM messages WHERE role='user';
            """);
        ReplacePayload("conversations.db", File.ReadAllBytes(raw));
        var error = Assert.Throws<InvalidDataException>(() => ProfileBackup.PreviewRestore(Archive, Restored, "other", Token));
        Assert.Contains("private reply excerpts", error.Message);
        Assert.False(Directory.Exists(Path.Combine(Restored, "profiles", "other")));
    }
}
