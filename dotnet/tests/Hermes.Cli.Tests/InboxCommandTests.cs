using Hermes.Core;

namespace Hermes.Cli.Tests;

public sealed class InboxCommandTests
{
    private static async Task<string> AddAsync(CliFixture fixture, string name)
    {
        var created = await fixture.Ok("routines", "add", "--name", name, "--schedule", "@weekly", "--prompt", "Review text", "--json");
        return created.Json.GetProperty("id").GetString()!;
    }

    private static async Task<string> RunAsync(CliFixture fixture, string routine, string body)
    {
        fixture.Answer = (_, _) => Task.FromResult(new ChatMessage("assistant", body));
        var run = await fixture.Ok("cron", "run", routine, "--json");
        return run.Json.GetProperty("id").GetString()!;
    }

    [Fact]
    public async Task InboxSupportsPreviewFullReadSessionLinkAndExplicitStateChanges()
    {
        using var f = new CliFixture();
        string routineId = await AddAsync(f, "Weekly review");
        string text = "Local fixture " + new string('a', 1000) + " complete";
        string runId = await RunAsync(f, routineId, text);
        var page = await f.Ok("routines", "inbox", "--unread", "--routine", routineId, "--status", "succeeded",
            "--query", "LOCAL fixture", "--json");
        Assert.Equal(1, page.Json.GetProperty("unreadCount").GetInt32());
        var row = Assert.Single(page.Json.GetProperty("items").EnumerateArray());
        Assert.Equal(runId, row.GetProperty("id").GetString());
        Assert.Equal("Weekly review", row.GetProperty("routineName").GetString());
        Assert.True(row.GetProperty("unread").GetBoolean());
        Assert.InRange(row.GetProperty("output").GetString()!.Length, 1, 640);
        string session = row.GetProperty("sessionId").GetString()!;
        var detail = await f.Ok("inbox", runId, "--json");
        Assert.Equal(text, detail.Json.GetProperty("output").GetString());
        Assert.True(detail.Json.GetProperty("unread").GetBoolean());
        Assert.Equal(1, (await f.Ok("inbox", "--json")).Json.GetProperty("unreadCount").GetInt32());

        var marked = await f.Ok("routines", "read", runId, "--json");
        Assert.Equal(0, marked.Json.GetProperty("unreadCount").GetInt32());
        Assert.Empty((await f.Ok("inbox", "--unread", "--json")).Json.GetProperty("items").EnumerateArray());
        await f.Ok("cron", "unread", runId);
        await f.Ok("sessions", "archive", session);
        var archived = await f.Ok("routines", "inbox", runId, "--json");
        Assert.True(archived.Json.GetProperty("unread").GetBoolean());
        Assert.False(archived.Json.TryGetProperty("sessionId", out _));
        Assert.Empty((await f.Ok("-p", "other", "inbox", "--json")).Json.GetProperty("items").EnumerateArray());
        Assert.Single(f.Requests);
    }

    [Fact]
    public async Task MarkAllCanTargetOneRoutineAndRejectsConflictingFilters()
    {
        using var f = new CliFixture();
        string one = await AddAsync(f, "First"), two = await AddAsync(f, "Second");
        string first = await RunAsync(f, one, "One result");
        await RunAsync(f, one, "Another result");
        await RunAsync(f, two, "Second result");
        await RunAsync(f, two, "[SILENT]");
        var page = await f.Ok("inbox", "--limit", "1", "--offset", "1", "--json");
        Assert.Equal(3, page.Json.GetProperty("unreadCount").GetInt32());
        Assert.Single(page.Json.GetProperty("items").EnumerateArray());
        Assert.Equal(2, (await f.Run("routines", "read", first, "--all")).Code);
        Assert.Equal(2, (await f.Run("routines", "read", "--all", "--status", "failed")).Code);
        Assert.Equal(2, (await f.Run("cron", "unread", "--all")).Code);
        Assert.Equal(2, (await f.Run("routines", "read", "--all", "--format", "stream-json")).Code);
        Assert.Equal(2, (await f.Run("routines", "read")).Code);
        Assert.Equal(2, (await f.Run("inbox", "--limit", "201")).Code);
        Assert.Equal(2, (await f.Run("inbox", "--status", "bad")).Code);
        var result = await f.Ok("routines", "read", "--all", "--routine", one, "--json");
        Assert.Equal(2, result.Json.GetProperty("changed").GetInt32());
        Assert.Equal(1, result.Json.GetProperty("unreadCount").GetInt32());
        var remaining = await f.Ok("inbox", "--unread", "--json");
        Assert.Equal(two, Assert.Single(remaining.Json.GetProperty("items").EnumerateArray()).GetProperty("routineId").GetString());
        var cleared = await f.Ok("routines", "read", "--all", "--json");
        Assert.Equal(0, cleared.Json.GetProperty("unreadCount").GetInt32());
        var chat = await f.RunWith("/inbox\n/inbox " + first + "\n/quit\n", true, "chat");
        Assert.True(chat.Code == 0, chat.Error);
        Assert.Contains("One result", chat.Out);
        Assert.Equal(4, f.Requests.Count);
    }
}
