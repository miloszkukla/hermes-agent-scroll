using System.IO.Compression;
using System.Text;
using Hermes.Application;
using Hermes.Storage;

namespace Hermes.Backup.Tests;

public sealed partial class BackupTests
{
    [Fact]
    public void PrivateHandoffStateNeverTravelsWithTheSourceConversation()
    {
        var source = Source;
        source.Save(new Preferences());
        string id;
        using (var store = new SessionStore(source.SessionsPath, source.Name))
        {
            id = store.Create("Keep the original").Id;
            store.Append(id, new("user", "original conversation"));
        }
        // Every transfer table has data. A projection must not copy any
        // operational row, including a recipient receipt in an isolated profile.
        Execute(source.SessionsPath, $"""
            INSERT INTO transfer_profiles VALUES('example','machine','local-token','stamp',1,
                'home','123','456','456','99','journal');
            INSERT INTO transfer_candidates VALUES('private-candidate','example','request','123','567','567',NULL,'journal',100);
            INSERT INTO transfer_offers VALUES('example','private-id','home',1,'{id}','title','proof',
                'private continuation offer',100,'receipt',1,NULL,'destination',1,2);
            INSERT INTO transfer_acceptances VALUES('local-acceptance','example','machine','proof','target',1);
            """);
        Write("conversations.db.transfer.hermes-live-test", "private proof");
        var plan = ProfileBackup.Preview(source, Archive, Token);
        Assert.Contains(plan.Warnings, warning => warning.Contains("Telegram destinations", StringComparison.Ordinal));
        ProfileBackup.Create(plan, Token);
        var raw = Path.Combine(_root.FullName, "portable.db");
        using (var zip = ZipFile.OpenRead(Archive))
        {
            Assert.DoesNotContain(zip.Entries, x => x.FullName.Contains("transfer", StringComparison.OrdinalIgnoreCase));
            zip.GetEntry("conversations.db")!.ExtractToFile(raw);
        }
        byte[] bytes = File.ReadAllBytes(raw);
        foreach (string value in new[] { "local-token", "private-candidate", "private continuation offer", "local-acceptance" })
            Assert.Equal(-1, bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(value)));
        var copy = ProfileBackup.Restore(ProfileBackup.PreviewRestore(Archive, Restored, source.Name, Token), Token);
        using var reopened = new AgentHost(copy);
        var status = reopened.TransferStatus();
        Assert.Null(status.Home);
        Assert.Null(status.Offer);
        Assert.Empty(status.Candidates);
        Assert.Equal("original conversation", Assert.Single(reopened.Store.Messages(id)).Content);
        foreach (string table in new[] { "transfer_profiles", "transfer_candidates", "transfer_offers", "transfer_acceptances" })
        {
            Assert.Equal(0L, Scalar(copy.SessionsPath, $"SELECT COUNT(*) FROM {table}"));
            Assert.Equal(1L, Scalar(source.SessionsPath, $"SELECT COUNT(*) FROM {table}"));
        }
    }

    [Theory]
    [InlineData("INSERT INTO transfer_profiles(profile,database_key,token,stamp,revision) VALUES('example','db','token','proof',0)")]
    [InlineData("INSERT INTO transfer_acceptances VALUES('id','example','db','proof','chat',1)")]
    [InlineData("DROP TABLE transfer_candidates")]
    public void RestoreRefusesAuthorityRowsAndPartialTransferSchemaEvenWithNewChecksums(string mutation)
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
}
