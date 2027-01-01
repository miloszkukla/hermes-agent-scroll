using System.IO.Compression;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Backup.Tests;

public sealed partial class BackupTests
{
    private const string CodexMeter = "codex-app-server/synthetic";
    private const string CodexTicket = "0123456789abcdef0123456789abcdef";

    private string SaveCodexSnapshot()
    {
        var source = Source;
        using var store = new SessionStore(source.SessionsPath, source.Name);
        using var other = new SessionStore(source.SessionsPath, "other");
        var timestamp = new DateTimeOffset(2027, 1, 1, 1, 0, 0, TimeSpan.Zero);
        string id = store.Create("Question").Id;
        store.Append(id, new("user", "private question"));
        store.AddUsage(id, 12, 4, CodexMeter, 6, timestamp);
        store.AddUsage(id, 0, 0, CodexMeter, timestamp: timestamp);
        other.AddUsage(other.Create().Id, 0, 0, CodexMeter, timestamp: timestamp);
        Execute(source.SessionsPath, $"""
            INSERT INTO usage_codex_unknown SELECT session_id, day, model, 1 FROM usage_by_day;
            INSERT INTO codex_dispatches SELECT session_id, id, '{CodexTicket}' FROM messages;
            """);
        SaveExample();
        string raw = Path.Combine(_root.FullName, "copy.db");
        using var zip = ZipFile.OpenRead(Archive);
        zip.GetEntry("conversations.db")!.ExtractToFile(raw);
        return raw;
    }

    [Fact]
    public void SnapshotKeepsOnlySelectedProfilesDailyUnknownUsageAndNoSettlementAuthority()
    {
        string raw = SaveCodexSnapshot();
        using (var db = Open(raw))
        using (var command = db.CreateCommand())
        {
            command.CommandText = "SELECT COUNT(*) FROM codex_dispatches";
            Assert.Equal(0L, command.ExecuteScalar());
            command.CommandText = "SELECT COUNT(*) FROM usage_codex_unknown";
            Assert.Equal(1L, command.ExecuteScalar());
        }
        Assert.Equal(-1, File.ReadAllBytes(raw).AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(CodexTicket)));
        var copy = ProfileBackup.Restore(ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token), Token);
        using var restored = new SessionStore(copy.SessionsPath, copy.Name);
        var report = restored.Usage();
        Assert.Equal(2, report.Requests);
        Assert.Equal(1, report.UnknownUsageRequests);
        Assert.Equal(new ModelUsage(CodexMeter, new TokenUsage(12, 4, 6), 2), Assert.Single(report.Models));
        Assert.Single(restored.List());
    }

    [Theory]
    [InlineData("UPDATE usage_codex_unknown SET requests=3")]
    [InlineData("UPDATE usage_codex_unknown SET requests=2")]
    [InlineData("INSERT INTO usage_service_tiers SELECT session_id,day,model,'fast','',1,input_tokens,output_tokens,cached_tokens,2 FROM usage_by_day")]
    [InlineData("INSERT INTO codex_dispatches SELECT session_id,id,NULL FROM messages")]
    [InlineData("DROP TABLE usage_codex_unknown")]
    [InlineData("UPDATE usage_by_day SET model='different-account-label'; UPDATE usage_codex_unknown SET model='different-account-label'")]
    public void RepackedCodexCountsCannotExceedOrConflictWithTheDailyLedger(string mutation)
    {
        string raw = SaveCodexSnapshot();
        Execute(raw, "PRAGMA foreign_keys=OFF; " + mutation);
        ReplacePayload("conversations.db", File.ReadAllBytes(raw));
        Assert.Throws<InvalidDataException>(() => ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token));
        Assert.False(Directory.Exists(Restored));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MixturesMayShareAModelLabelButCannotClaimTheSameRequest(bool overlap)
    {
        string raw = SaveCodexSnapshot();
        var run = Guid.NewGuid().ToString("N");
        Execute(raw, $"""
            INSERT INTO mixture_runs SELECT '{run}',session_id,2,day*864000000000,0,NULL FROM usage_by_day;
            INSERT INTO mixture_requests
                SELECT '{run}',0,'','',model,day*864000000000,1,input_tokens,output_tokens,cached_tokens FROM usage_by_day;
            """);
        if (overlap)
            Execute(raw, $"INSERT INTO mixture_requests SELECT '{run}',1,'','',model,day*864000000000,0,NULL,NULL,NULL FROM usage_by_day");
        ReplacePayload("conversations.db", File.ReadAllBytes(raw));
        if (overlap)
        {
            Assert.Throws<InvalidDataException>(() => ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token));
            Assert.False(Directory.Exists(Restored));
            return;
        }
        var copy = ProfileBackup.Restore(ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token), Token);
        using var store = new SessionStore(copy.SessionsPath, copy.Name);
        Assert.Equal(2, store.Usage().Requests);
        Assert.Equal(1, store.Usage().UnknownUsageRequests);
    }

    [Fact]
    public void LegacyBackupWithoutCodexLedgerStillRestoresItsKnownCharges()
    {
        string raw = SaveCodexSnapshot();
        Execute(raw, "DROP TABLE usage_codex_unknown; DROP TABLE codex_dispatches");
        ReplacePayload("conversations.db", File.ReadAllBytes(raw));
        var copy = ProfileBackup.Restore(ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token), Token);
        using var restored = new SessionStore(copy.SessionsPath, copy.Name);
        Assert.Equal(0, restored.Usage().UnknownUsageRequests);
        Assert.Equal(new ModelUsage(CodexMeter, new TokenUsage(12, 4, 6), 2), Assert.Single(restored.Usage().Models));
    }
}
