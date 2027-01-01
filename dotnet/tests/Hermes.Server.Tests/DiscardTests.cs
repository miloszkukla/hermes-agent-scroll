using Hermes.Gateway;
using Microsoft.Data.Sqlite;
using static System.Net.HttpStatusCode;
using static Hermes.Server.Tests.ApiFixture;

namespace Hermes.Server.Tests;

public sealed partial class RunQueueTests
{
    private static void ExecuteRegistry(ApiFixture api, string command, string session)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(api.Host.Profile.Home, "api-sessions.db"), Pooling = false
        }.ToString());
        connection.Open();
        using var sql = connection.CreateCommand();
        sql.CommandText = command;
        sql.Parameters.AddWithValue("$session", session);
        sql.ExecuteNonQuery();
    }

    [Fact]
    public async Task GatewaySettlementFaultFencesHttpUntilAnExactReviewWithoutChangingEarlierRetries()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        const string route = "/v1/chat/completions";
        var id = await api.NewSessionAsync();
        var prior = await api.SendAsync(HttpMethod.Post, route, Chat("earlier"), retry: "same", session: id);
        await using var viewer = new GatewayClient();
        await viewer.ConnectNativeAsync(api.Client.BaseAddress!, Key, Token);
        await viewer.ResumeAsync(id, Token);
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        viewer.Received += item =>
        {
            if (item.Type == "session.info" && item.Pending?.Any(p => p.Status == "unknown") == true)
                lost.TrySetResult();
        };
        ExecuteRegistry(api, """
            CREATE TRIGGER reject_receipt BEFORE UPDATE OF status ON admissions
            WHEN OLD.status='started' AND NEW.status='terminal' BEGIN SELECT RAISE(FAIL,'test'); END;
            """, id);
        var accepted = await viewer.SubmitAsync(id, "lost", cancellationToken: Token);
        await lost.Task.WaitAsync(Budget, Token);
        ExecuteRegistry(api, "DROP TRIGGER reject_receipt", id);

        var retry = await api.SendAsync(HttpMethod.Post, route, Chat("earlier"), retry: "same", session: id);
        Assert.Equal(Field(prior, "id"), Field(retry, "id"));
        await api.SendAsync(HttpMethod.Post, route, Chat("new"), Conflict, session: id);
        await api.SendAsync(HttpMethod.Post, $"/api/sessions/{id}/chat", new { input = "new", stream = false }, Conflict);
        await api.SendAsync(HttpMethod.Delete, "/api/sessions/" + id, expected: Conflict);
        await Submit(api, id, "new", "queue", expected: Conflict);
        Assert.Equal(2, api.Provider.Calls.Count);
        var review = await viewer.ReadDiscardAsync(id, Token);
        Assert.Equal("completed", (await viewer.ResolveUnknownAsync(review.Review(accepted.AdmissionId), Token)).Outcome);
        await api.SendAsync(HttpMethod.Post, route, Chat("new"), session: id);
        Assert.Equal(3, api.Provider.Calls.Count);
        Assert.Equal(["earlier", "lost", "new"], api.Provider.Calls.Last().Where(m => m.Role == "user").Select(m => m.Content));
    }

    [Fact]
    public async Task HttpLeaseAndLedgerCannotBeDiscardedAndUncertaintyStopsPromotion()
    {
        await using var api = new ApiFixture();
        var head = await Hold(api);
        var session = Session(head);
        var child = await Submit(api, session, "waiting", "queue", "waiting-key");
        await using var viewer = new GatewayClient();
        await viewer.ConnectNativeAsync(api.Client.BaseAddress!, Key, Token);
        await viewer.ResumeAsync(session, Token);
        ExecuteRegistry(api, """
            INSERT INTO admissions(id,session_id,submission_id,signature,epoch,status,generation)
            SELECT 'orphan',id,'orphan-input','unverified',(SELECT epoch FROM authority),'unknown',generation
            FROM api_sessions WHERE id=$session;
            """, session);

        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => viewer.ReadDiscardAsync(session, Token));
            foreach (var policy in new[] { "interrupt", "steer", "queue" })
                await Submit(api, session, "new", policy, expected: Conflict);
            await api.SendAsync(HttpMethod.Post, PathOf(head) + "/steer", new { input = "new" }, Conflict);
            Assert.False(api.Provider.Cancelled.Task.IsCompleted);
        }
        finally { api.Provider.Release.TrySetResult(); }

        var events = await Events(api, child);
        Assert.Equal("run.failed", Field(events[^1], "event"));
        Assert.Equal("not_dispatched", Field(events[^1], "reason"));
        var result = await api.SendAsync(HttpMethod.Get, PathOf(head));
        Assert.Equal("completed", Field(result, "status"));
        Assert.Equal("hello hold", Field(result, "output"));
        Assert.Equal(PathOf(child), PathOf(await Submit(api, session, "waiting", "queue", "waiting-key")));
        await viewer.ResumeAsync(session, Token);
        var lost = await viewer.ReadDiscardAsync(session, Token);
        Assert.Equal("orphan", Assert.Single(lost.Unknown).AdmissionId);
        Assert.Throws<ArgumentException>(() => lost.Review(Field(head, "run_id")!));
        var error = await Assert.ThrowsAsync<GatewayRpcException>(() => viewer.ResolveUnknownAsync(lost.Review("orphan"), Token));
        Assert.Equal("unknown_execution", error.Message);
        Assert.Single(api.Provider.Calls);
        Assert.Equal(["hold"], api.Host.Store.Messages(session).Where(m => m.Role == "user").Select(m => m.Content));
    }
}
