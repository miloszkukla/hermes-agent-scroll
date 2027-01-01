using Hermes.Core;
using Hermes.Gateway;

namespace Hermes.SessionServer.Tests;

public sealed class ReplayTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ReplayUsesMonotonicByteBoundedPagesAndRejectsAnExpiredEpoch()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var events = new Events(client);
        var chat = await client.CreateAsync(cancellationToken: Token);
        await client.SubmitAsync(chat.Id, "first", cancellationToken: Token);
        var completed = await events.NextAsync("message.complete");
        var idle = await events.NextAsync("session.info");
        Assert.Equal(completed.Sequence + 1, idle.Sequence);
        Assert.Empty(idle.Pending!);
        Assert.False(idle.Payload.GetProperty("running").GetBoolean());
        var types = new List<string>();
        long cursor = 0;
        bool more;
        do
        {
            var page = await client.RequestAsync("session.events.since", new
            {
                session_id = chat.Id, last_sequence = cursor, replay_epoch = chat.ReplayEpoch, max_bytes = 1
            }, Token);
            Assert.False(page.GetProperty("truncated").GetBoolean());
            var item = Assert.Single(page.GetProperty("events").EnumerateArray());
            Assert.Equal(++cursor, item.GetProperty("seq").GetInt64());
            Assert.Equal(cursor, page.GetProperty("last_sequence").GetInt64());
            types.Add(item.GetProperty("type").GetString()!);
            more = page.GetProperty("more").GetBoolean();
        }
        while (more && cursor < 50);
        Assert.Equal(idle.Sequence, cursor);
        Assert.Equal(events.All.Select(e => e.Type), types);
        var old = await client.RequestAsync("session.events.since", new
        {
            session_id = chat.Id, last_sequence = 0, replay_epoch = "other-owner"
        }, Token);
        Assert.True(old.GetProperty("snapshot_required").GetBoolean());
        Assert.Empty(old.GetProperty("events").EnumerateArray());
    }

    [Fact]
    public async Task TranscriptAboveTheFrameLimitUsesCursorPagesAndSkipsSystemRows()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        var session = api.Registry.Create();
        var payload = new string('a', 390_000);
        api.Host.Store.Append(session.Id, new("system", "hidden"));
        var content = Enumerable.Range(1, 23).Select(i => new ChatMessage(i % 2 == 0 ? "assistant" : "user", i + payload)).ToArray();
        api.Host.Store.AppendBatch(session.Id, content);
        await using var client = await api.ConnectAsync();
        var chat = await client.ResumeAsync(session.Id, Token);
        Assert.Equal(content.Select(m => m.Content), chat.Messages.Select(m => m.Content));
        var page = await client.RequestAsync("session.transcript", new { session_id = session.Id, limit = 2, order = "latest" }, Token);
        Assert.Equal([content[^2].Content, content[^1].Content],
            page.GetProperty("rows").EnumerateArray().Select(row => row.GetProperty("text").GetString()));
        var cursor = page.GetProperty("next_cursor").GetString();
        await Assert.ThrowsAsync<GatewayRpcException>(() => client.RequestAsync("session.transcript",
            new { session_id = session.Id, cursor, order = "oldest" }, Token));
    }

    [Fact]
    public async Task ChangingWorkspaceOutOfBandRevokesApiVisibility()
    {
        await using var api = new LocalApi();
        await api.StartAsync(enableWorkspace: true);
        await using var client = await api.ConnectAsync();
        var chat = await client.CreateAsync(cancellationToken: Token);
        api.Host.Store.SetWorkspace(chat.Id, null);
        Assert.Null(api.Registry.Get(chat.Id));
        Assert.Empty(api.Registry.List());
        await Assert.ThrowsAsync<GatewayRpcException>(() => client.SubmitAsync(chat.Id, "unsafe", cancellationToken: Token));
        Assert.Empty(api.Provider.Calls);
    }

    [Fact]
    public async Task ASecondOwnerCannotReuseTheSameApiRegistry()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        Assert.Throws<IOException>(() => new ApiSessionRegistry(api.Host));
    }
}
