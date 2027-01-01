using System.Text.Json;
using Microsoft.Data.Sqlite;
using static System.Net.HttpStatusCode;
using static Hermes.Server.Tests.ApiFixture;

namespace Hermes.Server.Tests;

public sealed partial class RunQueueTests
{
    private static void Execute(ApiFixture api, string command)
    {
        var path = Path.Combine(api.Host.Profile.Home, "api-turns.db");
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = command;
        query.ExecuteNonQuery();
    }

    [Theory]
    [InlineData("interrupt")]
    [InlineData("steer")]
    public async Task RejectedAdmissionNeitherControlsTheHeadNorReservesTheRetryKey(string policy)
    {
        await using var api = new ApiFixture();
        var head = await Hold(api);
        string session = Session(head);
        Execute(api, """
            CREATE TRIGGER reject_turn BEFORE INSERT ON turns
            BEGIN SELECT RAISE(ABORT, 'fixture admission refusal'); END;
            """);
        var denied = await Submit(api, session, "ignored", policy, "refused", ServiceUnavailable);
        Assert.DoesNotContain("fixture admission refusal", denied.GetRawText());
        Assert.Equal("storage_unavailable", Field(denied.GetProperty("error"), "code"));
        Assert.False(api.Provider.Cancelled.Task.IsCompleted);
        Execute(api, "DROP TRIGGER reject_turn");
        var child = await Submit(api, session, "admitted", "queue", "refused");
        Assert.False(child.GetProperty("replayed").GetBoolean());
        api.Provider.Release.TrySetResult();
        Assert.DoesNotContain(await Events(api, head), row => Field(row, "event") == "run.steered");
        Assert.Equal("hello admitted", Field((await Events(api, child))[^1], "output"));
        Assert.Equal(2, api.Provider.Calls.Count);
    }

    [Theory]
    [InlineData("interrupt")]
    [InlineData("steer")]
    public async Task RejectedDecisionAfterAdmissionKeepsTheOriginalQueuePositionAndRetryReceipt(string policy)
    {
        await using var api = new ApiFixture();
        var head = await Hold(api);
        string session = Session(head);
        Execute(api, """
            CREATE TRIGGER reject_decision BEFORE UPDATE OF snapshot ON turns
            WHEN json_extract(NEW.snapshot,'$.Delivery') IN ('interrupted','steered')
            BEGIN SELECT RAISE(ABORT, 'fixture decision refusal'); END;
            """);
        var first = await Submit(api, session, "earlier", "queue");
        var child = await Submit(api, session, "later", policy, "retry");
        Assert.Equal("queued", Field(child, "delivery"));
        Assert.False(api.Provider.Cancelled.Task.IsCompleted);
        Execute(api, "DROP TRIGGER reject_decision");
        var replay = await Submit(api, session, "later", policy, "retry");
        Assert.Equal(PathOf(child), PathOf(replay));
        Assert.Equal("queued", Field(replay, "delivery"));
        api.Provider.Release.TrySetResult();
        Assert.DoesNotContain(await Events(api, head), row => Field(row, "event") == "run.steered");
        Assert.Equal("hello earlier", Field((await Events(api, first))[^1], "output"));
        Assert.Equal("hello later", Field((await Events(api, child))[^1], "output"));
        Assert.Equal(["hold", "earlier", "later"], api.Provider.Calls.Select(call => call[^1].Content));
    }

    [Fact]
    public async Task AFailedDispatchWriteSkipsTheProviderAndSurvivesRestartWithoutReplay()
    {
        await using var api = new ApiFixture();
        string session = Session(await Hold(api));
        var child = await Submit(api, session, "declined", "queue", "dispatch");
        Execute(api, """
            CREATE TRIGGER reject_dispatch BEFORE UPDATE OF snapshot ON turns
            WHEN json_extract(NEW.snapshot,'$.Status')='in_progress'
            BEGIN SELECT RAISE(ABORT, 'fixture dispatch refusal'); END;
            """);
        api.Provider.Release.TrySetResult();
        var events = await Events(api, child);
        Assert.Equal(["run.queued", "run.failed"], events.Select(row => Field(row, "event")));
        Assert.Equal("not_dispatched", Field(events[^1], "reason"));
        Execute(api, "DROP TRIGGER reject_dispatch");
        await api.StopAsync();
        await api.StartAsync();
        var replay = await Submit(api, session, "declined", "queue", "dispatch");
        Assert.Equal(PathOf(child), PathOf(replay));
        Assert.Equal("failed", Field(replay, "status"));
        Assert.Single(api.Provider.Calls);
    }

    [Fact]
    public async Task APriorVersionReceiptAcceptsAnUnchangedSubmissionWithNoPolicy()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        string session = await api.NewSessionAsync();
        await api.StopAsync();
        const string key = "older-version";
        string retry = ApiInput.Hash($"Run\n{session}\n{key}");
        var previous = new
        {
            Kind = TurnKind.Run, Session = session, Conversation = (string?)null, PreviousResponse = (string?)null,
            Instructions = (string?)null, History = Array.Empty<Core.ChatMessage>(), Prompt = new Core.ChatMessage("user", "original"),
            Stream = false, Store = true, RetryKey = retry
        };
        var signature = ApiInput.Hash(JsonSerializer.Serialize(previous));
        using (var ledger = new TurnLedger(api.Host.Profile.Home))
            ledger.Admit(new TurnState("run_original", TurnKind.Run, session, HermesApi.Model,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(), "completed", "original reply"), retry, signature);
        Execute(api, """
            UPDATE turns SET snapshot=json_remove(snapshot,'$.Delivery','$.WasQueued','$.Promoted','$.Reason','$.SteerEvidence')
            WHERE id='run_original'
            """);
        await api.StartAsync();
        var receipt = await api.SendAsync(HttpMethod.Post, Runs, new { input = "original" }, Accepted, key, session);
        Assert.Equal("run_original", Field(receipt, "run_id"));
        Assert.True(receipt.GetProperty("replayed").GetBoolean());
        Assert.False(receipt.TryGetProperty("delivery", out _));
        Assert.Equal("original reply", Field((await Events(api, receipt))[^1], "output"));
        await Submit(api, session, "original", "interrupt", key, Conflict);
        Assert.Empty(api.Provider.Calls);
    }
}
