using Microsoft.Data.Sqlite;
using static Hermes.Server.Tests.ApiFixture;
using static System.Net.HttpStatusCode;

namespace Hermes.Server.Tests;

public sealed class WebhookReplayTests
{
    [Fact]
    public async Task ConcurrentRetriesCommitOnceEvenIfSenderAndListenerDisconnect()
    {
        await using var hook = new WebhookFixture();
        await hook.StartAsync();
        const string body = """{"message":"hold"}""";
        long stamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var replies = await Task.WhenAll(Enumerable.Range(0, 12).Select(index =>
            hook.SendAsync(null, body, timestamp: stamp, change: r => r.Headers.Add("X-Request-ID", index.ToString()))));
        Assert.Single(replies.Select(r => r.GetProperty("delivery_id").GetString()).Distinct());
        Assert.Single(replies, r => r.GetProperty("status").GetString() == "accepted");
        Assert.Equal(11, replies.Count(r => r.GetProperty("status").GetString() == "duplicate"));
        await hook.Api.Provider.Paused.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await hook.Api.StopAsync();
        await hook.Api.Provider.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await hook.StartAsync();
        var replay = await hook.SendAsync(OK, body, timestamp: stamp);
        Assert.Equal("duplicate", replay.GetProperty("status").GetString());
        Assert.Single(hook.Api.Provider.Calls);
    }

    [Fact]
    public async Task ReceiptSurvivesChatDeletionAndConfigurationChangeButIsScopedToRoute()
    {
        await using var hook = new WebhookFixture();
        await hook.StartAsync("github");
        await hook.SendAsync(Accepted);
        await hook.IdleAsync();
        var list = await hook.Api.SendAsync(HttpMethod.Get, "/api/sessions");
        string id = Assert.Single(list.GetProperty("data").EnumerateArray()).GetProperty("id").GetString()!;
        await hook.Api.SendAsync(HttpMethod.Delete, "/api/sessions/" + id);
        await hook.Api.StopAsync();
        await hook.StartAsync("github", prompt: "new template {message}");
        var result = await hook.SendAsync(OK, id: "changed-unsigned-delivery-id");
        Assert.Equal("duplicate", result.GetProperty("status").GetString());
        var empty = await hook.Api.SendAsync(HttpMethod.Get, "/api/sessions");
        Assert.Empty(empty.GetProperty("data").EnumerateArray());
        await hook.Api.StopAsync();
        await hook.StartAsync("github", route: "other");
        await hook.SendAsync(Accepted);
        await hook.IdleAsync();
        Assert.Equal(2, hook.Api.Provider.Calls.Count);
    }

    [Fact]
    public async Task StandardDeliveryUsesSignedIdAndIgnoresUnrelatedHeaders()
    {
        await using var hook = new WebhookFixture();
        await hook.StartAsync("standard");
        await hook.SendAsync(Accepted);
        var duplicate = await hook.SendAsync(OK, """{"message":"provider retried with another value"}""",
            change: r => r.Headers.Add("X-GitHub-Delivery", "unsigned-id"));
        Assert.Equal("duplicate", duplicate.GetProperty("status").GetString());
        await hook.SendAsync(Accepted, id: "signed-id-2");
        await hook.IdleAsync();
        Assert.Equal(2, hook.Api.Provider.Calls.Count);
    }

    [Fact]
    public async Task FullWebhookCapacityLeavesRoomForApiAndRefusesBeforeRecordingTheReceipt()
    {
        await using var hook = new WebhookFixture();
        await hook.StartAsync("github");
        await hook.SendAsync(Accepted, """{"message":"hold","n":1}""");
        await hook.SendAsync(Accepted, """{"message":"hold","n":2}""");
        await hook.Api.Provider.Paused.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await hook.SendAsync(ServiceUnavailable);
        var reply = await hook.Api.SendAsync(HttpMethod.Post, "/v1/chat/completions", Chat("ordinary"));
        Assert.Contains("hello ordinary", reply.GetRawText());
        hook.Api.Provider.Release.TrySetResult();
        await hook.IdleAsync();
        await hook.SendAsync(Accepted);
        await hook.IdleAsync();
        Assert.Equal(4, hook.Api.Provider.Calls.Count);
    }

    [Fact]
    public async Task RejectedTurnInsertRollsBackReceiptAndRemovesEmptySession()
    {
        await using var hook = new WebhookFixture();
        await hook.StartAsync("github");
        var path = Path.Combine(hook.Api.Host.Profile.Home, "api-turns.db");
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = """
            CREATE TRIGGER reject_turn BEFORE INSERT ON turns
            BEGIN SELECT RAISE(ABORT, 'fixture turn refusal'); END;
            """;
        query.ExecuteNonQuery();
        var denied = await hook.SendAsync(ServiceUnavailable);
        Assert.DoesNotContain("fixture turn refusal", denied.GetRawText());
        Assert.Empty(hook.Api.Provider.Calls);
        var list = await hook.Api.SendAsync(HttpMethod.Get, "/api/sessions");
        Assert.Empty(list.GetProperty("data").EnumerateArray());
        query.CommandText = "SELECT COUNT(*) FROM webhook_receipts";
        Assert.Equal(0L, query.ExecuteScalar());
        query.CommandText = "DROP TRIGGER reject_turn";
        query.ExecuteNonQuery();
        await hook.SendAsync(Accepted);
        await hook.IdleAsync();
        Assert.Single(hook.Api.Provider.Calls);
    }

    [Fact]
    public async Task DeadlineStopsTheProviderWithoutRepeatingTheDelivery()
    {
        await using var hook = new WebhookFixture();
        await hook.StartAsync("github", timeoutSeconds: 1);
        const string body = """{"message":"hold"}""";
        await hook.SendAsync(Accepted, body);
        await hook.Api.Provider.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await hook.IdleAsync();
        Assert.Equal("duplicate", (await hook.SendAsync(OK, body)).GetProperty("status").GetString());
        Assert.Single(hook.Api.Provider.Calls);
    }

    [Fact]
    public async Task FailureIsNotReturnedToSenderAndReplayWindowEventuallyExpires()
    {
        await using var hook = new WebhookFixture();
        await hook.StartAsync("github");
        const string body = """{"message":"fail"}""";
        await hook.SendAsync(Accepted, body);
        await hook.IdleAsync();
        var duplicate = await hook.SendAsync(OK, body);
        Assert.Equal("duplicate", duplicate.GetProperty("status").GetString());
        Assert.DoesNotContain("unsafe-fixture-key", duplicate.GetRawText());
        await hook.Api.StopAsync();

        var path = Path.Combine(hook.Api.Host.Profile.Home, "api-turns.db");
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "UPDATE webhook_receipts SET created=$past";
            command.Parameters.AddWithValue("$past", DateTimeOffset.UtcNow.AddHours(-25).ToUnixTimeSeconds());
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        await hook.StartAsync("github");
        await hook.SendAsync(Accepted, body);
        await hook.IdleAsync();
        Assert.Equal(2, hook.Api.Provider.Calls.Count);
    }
}
