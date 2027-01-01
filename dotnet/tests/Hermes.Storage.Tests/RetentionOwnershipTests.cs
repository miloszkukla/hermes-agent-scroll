using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed partial class RetentionTests
{
    private const string Off = """{"decision":"off"}""";

    [Fact]
    public void Any_idle_client_blocks_activation_and_deletion_even_in_another_profile()
    {
        Assert.Equal(3L, Sql("PRAGMA user_version", ""));
        Assert.True(_store.RetentionCapable);
        Assert.True(_peer.RetentionCapable);
        var item = Archive(Chat());
        Assert.False(_store.RetentionAlone());
        Assert.False(_peer.RetentionAlone());
        Assert.False(_store.SetRetentionPolicy(Policy, Off, () => throw new InvalidOperationException()));
        Assert.False(_store.TryDeleteRetained(item, () => throw new InvalidOperationException(), Token, Policy));
        _peer.Dispose();
        Assert.True(_store.RetentionAlone());
        using (var other = new SessionStore(Database, "other"))
        {
            Assert.Null(other.ReadRetentionPolicy());
            Assert.False(_store.RetentionAlone());
            Assert.False(other.SetRetentionPolicy(null, Policy, () => throw new InvalidOperationException()));
            Assert.False(_store.TryDeleteRetained(item, () => true, Token, Policy));
        }
        Assert.True(_store.RetentionAlone());
        Assert.True(_store.TryDeleteRetained(item, () => true, Token, Policy));
    }

    [Fact]
    public void Revocation_does_not_wait_for_idle_peers_and_stale_review_cannot_survive_reactivation()
    {
        var item = Archive(Chat());
        Assert.Equal(Policy, _peer.ReadRetentionPolicy());
        Assert.False(_peer.SetRetentionPolicy(null, Off, () => true, requireAlone: false));
        Assert.False(_peer.SetRetentionPolicy(Policy, Off, () => false, requireAlone: false));
        Assert.True(_peer.SetRetentionPolicy(Policy, Off, () => true, requireAlone: false));
        Assert.Equal(Off, _store.ReadRetentionPolicy());
        Assert.False(_store.SetRetentionPolicy(Off, Policy, () => true));
        _peer.Dispose();
        Assert.False(_store.TryDeleteRetained(item, () => throw new InvalidOperationException(), Token, Policy));
        Assert.True(_store.SetRetentionPolicy(Off, Policy, () => true));
        Assert.Equal(3L, Sql("SELECT revision FROM retention_policies WHERE profile='work'", ""));
        Assert.False(_store.TryDeleteRetained(item, () => throw new InvalidOperationException(), Token, Policy));
        var current = Assert.Single(Review());
        Assert.False(_store.TryDeleteRetained(current, () => true, Token));
        Assert.False(_store.TryDeleteRetained(current, () => true, Token, Off));
        Assert.True(_store.TryDeleteRetained(current, () => true, Token, Policy));
    }

    [Fact]
    public void Malformed_or_oversized_receipts_never_replace_the_policy()
    {
        _peer.Dispose();
        Assert.Throws<ArgumentException>(() => _store.SetRetentionPolicy(Policy, "[]", () => true));
        string oversized = JsonSerializer.Serialize(new { value = new string('a', 4096) });
        Assert.Throws<ArgumentException>(() => _store.SetRetentionPolicy(Policy, oversized, () => true));
        Assert.ThrowsAny<JsonException>(() => _store.SetRetentionPolicy(Policy, """{"k":1,"k":2}""", () => true));
        Assert.Equal(Policy, _store.ReadRetentionPolicy());
        Assert.Equal(1L, Sql("SELECT revision FROM retention_policies WHERE profile='work'", ""));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void An_older_profile_remains_writable_and_cannot_enroll_new_chats(int version)
    {
        string path = Path.Combine(_root.FullName, "legacy.db");
        using var ledger = new SqliteConnection($"Data Source={path};Pooling=False");
        ledger.Open();
        using var command = ledger.CreateCommand();
        command.CommandText = $"PRAGMA application_id=0x484D5331; PRAGMA user_version={version}";
        command.ExecuteNonQuery();
        using var client = new SessionStore(path, "work");
        command.CommandText = "PRAGMA user_version";
        Assert.Equal(2L, command.ExecuteScalar());
        Assert.False(client.RetentionCapable);
        Assert.False(client.RetentionAlone());
        Assert.Null(client.ReadRetentionPolicy());
        Assert.False(client.SetRetentionPolicy(null, Policy, () => true));
        string id = client.CreateBound(null, null, "model", _route, interactive: true).Id;
        client.ArchiveInteractive(id, true);
        Assert.True(client.Get(id)!.Archived);
        Assert.Empty(client.ReviewRetention(DateTimeOffset.UtcNow, token: Token));
        command.CommandText = "SELECT 1 FROM sqlite_schema WHERE name LIKE 'retention_%'";
        Assert.Null(command.ExecuteScalar());
        Assert.False(File.Exists(path + ".hermes-retention"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void A_legacy_header_write_immediately_revokes_the_proof_and_reopening_cannot_grant_it_again(int version)
    {
        var item = Archive(Chat());
        _peer.Dispose();
        Sql($"PRAGMA user_version={version}", "");
        Assert.False(_store.RetentionCapable);
        Assert.False(_store.TryDeleteRetained(item, () => throw new InvalidOperationException(), Token, Policy));
        Assert.Empty(Review());
        using (var reopened = new SessionStore(Database, "work"))
        {
            Assert.Equal(2L, Sql("PRAGMA user_version", ""));
            Assert.False(reopened.RetentionCapable);
            Assert.Null(Sql("SELECT 1 FROM retention_database", ""));
        }
        Sql("PRAGMA user_version=3", "");
        Assert.False(_store.RetentionCapable);
        using var copy = new SessionStore(Database, "work");
        Assert.False(copy.RetentionCapable);
        Assert.NotNull(copy.Get(item.Id));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("changed")]
    [InlineData("lost registration")]
    public void Missing_or_ambiguous_evidence_is_never_reconstructed(string kind)
    {
        var item = Archive(Chat());
        _peer.Dispose();
        _store.Dispose();
        string marker = Database + ".hermes-retention";
        if (kind == "missing") File.Delete(marker);
        if (kind == "changed") File.WriteAllBytes(marker, [1]);
        if (kind == "lost registration") Sql("DELETE FROM retention_database", "");
        using var reopened = new SessionStore(Database, "work");
        Assert.False(reopened.RetentionCapable);
        Assert.Null(reopened.ReadRetentionPolicy());
        Assert.Null(Sql("SELECT 1 FROM retention_database", ""));
        if (kind == "missing") Assert.False(File.Exists(marker));
        Assert.NotNull(reopened.Get(item.Id));
        string fresh = reopened.CreateBound(null, null, "model", _route, interactive: true).Id;
        reopened.ArchiveInteractive(fresh, true);
        Assert.Empty(reopened.ReviewRetention(DateTimeOffset.UtcNow, token: Token));
    }

    [Fact]
    public void Backup_targets_get_the_schema_but_no_proof_or_approval()
    {
        string target = Path.Combine(_root.FullName, "target.db");
        using (var copy = SessionStore.CreateBackupTarget(target, "work"))
        {
            Assert.False(copy.RetentionCapable);
            Assert.Null(copy.ReadRetentionPolicy());
            Assert.False(copy.SetRetentionPolicy(null, Policy, () => true));
        }
        using var reopened = new SessionStore(target, "work");
        Assert.False(reopened.RetentionCapable);
        Assert.False(File.Exists(target + ".hermes-retention"));
        Assert.Throws<InvalidDataException>(() => SessionStore.CreateBackupTarget(Database, "work"));
        Assert.True(_store.RetentionCapable);
        Assert.Equal(Policy, _store.ReadRetentionPolicy());
    }
}
