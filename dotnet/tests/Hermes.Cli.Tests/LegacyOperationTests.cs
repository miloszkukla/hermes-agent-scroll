using Hermes.Storage;
using Microsoft.Data.Sqlite;

namespace Hermes.Cli.Tests;

public sealed class LegacyOperationTests
{
    private static string OldWorker(CliFixture f)
    {
        string id;
        using (var store = new SessionStore(f.Profile.SessionsPath, f.Profile.Name))
        {
            id = store.Create("private legacy title").Id;
            store.Append(id, new("user", "private legacy prompt"));
        }

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = f.Profile.SessionsPath, Pooling = false
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            DROP TRIGGER lifetime_worker_start; DROP TRIGGER lifetime_worker_end;
            DROP TRIGGER lifetime_side_start; DROP TRIGGER lifetime_side_end;
            DROP TRIGGER lifetime_execution_start; DROP TRIGGER lifetime_execution_end;
            DROP TRIGGER lifetime_library_claim;
            DROP INDEX worker_owner; DROP INDEX side_owner; DROP INDEX side_ticket;
            DROP INDEX execution_ticket; DROP INDEX library_ticket;
            DROP TABLE legacy_lifetimes; DROP TABLE lifetime_markers;
            PRAGMA user_version=1;
            INSERT INTO worker_outcomes(id,session_id,parent_prompt,batch_id,number,background,status,owner,started)
            SELECT lower(hex(randomblob(16))),$id,id,lower(hex(randomblob(16))),1,0,0,lower(hex(randomblob(16))),$now
            FROM messages WHERE session_id=$id;
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.UtcTicks);
        Assert.Equal(1, command.ExecuteNonQuery());
        return id;
    }

    [Fact]
    public async Task LegacyOpsStatusUsesCountsOnlyAndAnExplicitDecisionDoesNotReplayWork()
    {
        using var f = new CliFixture();
        string id = OldWorker(f);
        var status = await f.Ok("sessions", "recover-legacy", "--json");
        Assert.Equal(1, status.Json.GetProperty("workers").GetInt32());
        Assert.Equal(1, status.Json.GetProperty("total").GetInt32());
        Assert.DoesNotContain("private legacy", status.Out + status.Error);
        Assert.DoesNotContain(id, status.Out + status.Error);
        var explicitStatus = await f.Ok("session", "recover-legacy", "status");
        Assert.Contains("Legacy workers   1", explicitStatus.Out);
        Assert.DoesNotContain("private legacy", explicitStatus.Out);
        var approved = await f.RunWith("y\n", true, "sessions", "recover-legacy", "interrupt");
        Assert.Equal(0, approved.Code);
        Assert.Contains("Close every older Hermes .NET client", approved.Error);
        Assert.Contains("Recovered 1", approved.Out);
        Assert.DoesNotContain("private legacy", approved.Out + approved.Error);
        using var store = new SessionStore(f.Profile.SessionsPath, f.Profile.Name);
        Assert.Equal(WorkerStatus.Interrupted, Assert.Single(store.Workers(id)).Status);
        Assert.Equal("private legacy prompt", Assert.Single(store.Messages(id)).Content);
        var again = await f.RunWith("", true, "sessions", "recover-legacy", "interrupt");
        Assert.Equal(0, again.Code);
        Assert.Contains("No legacy operations", again.Out);
        Assert.DoesNotContain("Allow once?", again.Error);
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData(true, "no\n", "--yes")]
    [InlineData(true, "", "--yes")]
    [InlineData(false, "yes\n", "--yes")]
    [InlineData(true, "yes\n", "--json")]
    [InlineData(true, "yes\n", "--gateway")]
    [InlineData(true, "yes\n", "--portal")]
    [InlineData(true, "yes\n", "another")]
    public async Task LegacyOpsNeverAssumeConsent(bool interactive, string input, string option)
    {
        using var f = new CliFixture();
        string id = OldWorker(f);
        var result = await f.RunWith(input, interactive, "sessions", "recover-legacy", "interrupt", option);
        Assert.NotEqual(0, result.Code);
        Assert.DoesNotContain("private legacy", result.Out + result.Error);
        using var store = new SessionStore(f.Profile.SessionsPath, f.Profile.Name);
        Assert.Equal(1, store.ReviewLegacyOperations().Total);
        Assert.Equal(WorkerStatus.Running, Assert.Single(store.Workers(id)).Status);
        Assert.Empty(f.Requests);
    }
}
