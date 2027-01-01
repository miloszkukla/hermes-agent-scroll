namespace Hermes.Codex.Tests;

public sealed partial class WireTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CodexThreadReceivesEarlyNotificationsAndRejectsDuplicateCompletion(bool duplicate)
    {
        var token = TestContext.Current.CancellationToken;
        using var pipe = new Pipe();
        await using var wire = await pipe.ConnectAsync();
        var starting = CodexThread.StartAsync(wire, "stub-model", token);
        var open = await pipe.NextAsync();
        Assert.Equal("thread/start", open.GetProperty("method").GetString());
        var result = CodexThreadTests.Confirmed();
        pipe.Send(new { method = "thread/started", @params = new { thread = result["thread"] }, emittedAtMs = 100L });
        pipe.Send(new { id = open.GetProperty("id"), result });
        var thread = await starting.WaitAsync(Limit, token);
        var shown = new List<string>();
        var sending = thread.SendAsync("fresh question", shown.Add, token);
        var request = await pipe.NextAsync();
        Assert.Equal("turn/start", request.GetProperty("method").GetString());
        const string threadId = "thread-1", turnId = "accepted-turn";
        var running = new { id = turnId, status = "inProgress", items = Array.Empty<object>() };
        pipe.Send(new { method = "turn/started", @params = new { threadId, turn = running }, emittedAtMs = 101L });
        pipe.Send(new
        {
            method = "item/agentMessage/delta",
            @params = new { threadId, turnId, itemId = "a", delta = Secret },
            emittedAtMs = 102L
        });
        var item = new { id = "a", type = "agentMessage", phase = "final_answer", text = "Final ✓" };
        pipe.Send(new { method = "item/completed", @params = new { threadId, turnId, item }, emittedAtMs = 103L });
        var done = new
        {
            method = "turn/completed",
            @params = new { threadId, turn = new { id = turnId, status = "completed", items = new[] { item } } },
            emittedAtMs = 104L
        };
        pipe.Send(done);
        if (duplicate) pipe.Send(done);

        // Placing the response last fences all prior notifications without any timing assumptions.
        pipe.Send(new { id = request.GetProperty("id"), result = new { turn = running } });
        if (duplicate)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => sending.WaitAsync(Limit, token));
            Assert.Empty(shown);
        }
        else
        {
            var reply = await sending.WaitAsync(Limit, token);
            Assert.Equal("Final ✓", reply.Text);
            Assert.Equal(reply.Text, Assert.Single(shown));
        }
        Assert.False(pipe.HasWrites);
    }
}
