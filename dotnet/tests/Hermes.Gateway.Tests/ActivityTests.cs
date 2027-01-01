using System.Text.Json;
using System.Threading.Channels;

namespace Hermes.Gateway.Tests;

public sealed class ActivityTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task InboxSharesReadStateWithoutMountingAChatOrSendingAClientProfile()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var list = client.ListInboxAsync(1, Token);
        var request = await peer.RequestAsync("inbox.list");
        Assert.Equal(1, request.Params.GetProperty("limit").GetInt32());
        Assert.False(request.Params.TryGetProperty("profile", out _));
        await peer.ResultAsync(request, new
        {
            items = new[]
            {
                new { session_id = "run-1", job_id = "job-1", job_name = "Morning", delivered_at = 3600.5,
                    preview = "Daily report", unread = true, running = false }
            },
            unread_count = 8
        });
        var page = await list;
        Assert.Equal(8, page.UnreadCount);
        Assert.Equal(new GatewayInboxItem("run-1", "job-1", "Morning", DateTimeOffset.FromUnixTimeMilliseconds(3600500),
            "Daily report", true, false), Assert.Single(page.Items));
        foreach (bool read in new[] { true, false })
        {
            var change = client.SetInboxReadAsync("run-1", read, Token);
            var sent = await peer.RequestAsync("inbox.read");
            Assert.Equal("run-1", sent.Params.GetProperty("session_id").GetString());
            Assert.Equal(read, sent.Params.GetProperty("read").GetBoolean());
            Assert.False(sent.Params.TryGetProperty("profile", out _));
            await peer.ResultAsync(sent, new { session_id = "run-1", unread = !read });
            Assert.Equal(!read, await change);
        }
    }

    [Theory]
    [InlineData("bad-count")]
    [InlineData("foreign-profile")]
    [InlineData("foreign-item")]
    [InlineData("bad-time")]
    [InlineData("duplicate")]
    [InlineData("too-many")]
    [InlineData("bad-status")]
    public async Task InvalidInboxEntriesNeverBecomeNavigationTargets(string mode)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var task = client.ListInboxAsync(mode == "too-many" ? 1 : 50, Token);
        var request = await peer.RequestAsync("inbox.list");
        object item = new
        {
            session_id = "chat", job_id = "job", job_name = "private-name", preview = "private-preview",
            unread = true, running = mode == "bad-status" ? (object)"true" : false,
            profile_id = mode == "foreign-item" ? "another" : "default", delivered_at = mode == "bad-time" ? -1 : 1
        };
        await peer.ResultAsync(request, new
        {
            items = mode is "duplicate" or "too-many" ? new[] { item, item } : new[] { item },
            unread_count = mode == "bad-count" ? 0 : 2, profile_id = mode == "foreign-profile" ? "another" : "default"
        });
        var problem = await Assert.ThrowsAsync<InvalidDataException>(() => task);
        Assert.DoesNotContain("private-", problem.ToString());
        Assert.True(client.IsConnected);
    }

    [Theory]
    [InlineData("different", false, "default")]
    [InlineData("chat", true, "default")]
    [InlineData("chat", false, "other")]
    public async Task ReceiptMustConfirmTheRequestedSessionAndState(string session, bool unread, string profile)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var task = client.SetInboxReadAsync("chat", cancellationToken: Token);
        var request = await peer.RequestAsync("inbox.read");
        await peer.ResultAsync(request, new { session_id = session, unread, profile_id = profile });
        await Assert.ThrowsAsync<InvalidDataException>(() => task);
    }

    [Fact]
    public async Task BadInboxArgumentsAndCancellationFailBeforeConnecting()
    {
        await using var client = new GatewayClient();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.ListInboxAsync(0, Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.ListInboxAsync(201, Token));
        await Assert.ThrowsAsync<ArgumentException>(() => client.SetInboxReadAsync("a\nb", cancellationToken: Token));
        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ListInboxAsync(200, stop.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SetInboxReadAsync("chat", false, stop.Token));
    }

    [Fact]
    public async Task PickerPreservesTheReadWatermarkAndTheOwnersWorkspace()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var task = client.ListAsync(cancellationToken: Token);
        await peer.ResultAsync(await peer.RequestAsync("session.list"), new
        {
            sessions = new[] { new { session_id = "live", message_count = 2, running = true,
                last_reply = "Most recent", unread = true, last_read_at = 0, cwd = "/project/sub",
                workspace = "/project", git_branch = "main", preview = "Question" } }
        });
        await peer.ResultAsync(await peer.RequestAsync("session.list"), new
        {
            sessions = new[] { new { session_id = "stored", message_count = 1, title = "Archive" } }
        });
        var sessions = await task;
        var live = Assert.Single(sessions, row => row.IsRunning);
        Assert.True(live.Unread);
        Assert.Equal(DateTimeOffset.UnixEpoch, live.LastReadAt);
        Assert.Equal("Most recent", live.LastReply);
        Assert.Equal("Question", live.Preview);
        Assert.Equal("main", live.GitBranch);
        Assert.Equal("/project", live.Workspace);
        Assert.Equal("/project/sub", live.Cwd);
        var stored = Assert.Single(sessions, row => !row.IsRunning);
        Assert.False(stored.Unread);
        Assert.Null(stored.LastReadAt);
    }

    [Fact]
    public async Task SummarySkipsHistoryAndOpenRequestsAcrossAReplayGapAndCanUpgradeToAFullChat()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var events = Channel.CreateUnbounded<GatewayEvent>();
        client.Received += ev => events.Writer.TryWrite(ev);
        async Task ReplySummary(int revision)
        {
            var call = await peer.RequestAsync("session.resume");
            Assert.Equal("chat", call.Params.GetProperty("session_id").GetString());
            Assert.True(call.Params.GetProperty("omit_messages").GetBoolean());
            await peer.ResultAsync(call, new
            {
                session_id = "chat", subscription_id = "sub", replay_epoch = "e", running = true,
                revision = 4, last_sequence = 1, execution_generation = 2,
                messages_omitted = true, message_count = 5000,
                open_requests = new[] { new { id = "unrelated", method = "custom.request" } },
                todo_state = new { revision, todos = new[] { new { id = "a", status = "pending", content = "A" } } }
            });
        }
        var report = client.ResumeSummaryAsync("chat", Token);
        await ReplySummary(1);
        var first = await report.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.Empty(first.Messages);
        Assert.True(first.IsRunning);
        Assert.Equal(1, client.CurrentPlan("chat")?.Revision);
        await peer.EventAsync(new { type = "session.replay_gap", session_id = "chat", replay_epoch = "e" });
        await ReplySummary(2);
        var update = await events.Reader.ReadAsync(Token);
        var second = Assert.IsType<GatewaySnapshot>(update.Snapshot);
        Assert.Empty(second.Messages);
        Assert.Equal(2, client.CurrentPlan("chat")?.Revision);

        var chat = client.ResumeAsync("chat", Token);
        var call = await peer.RequestAsync("session.resume");
        Assert.False(call.Params.TryGetProperty("omit_messages", out _));
        await peer.ReplySnapshotAsync(call, epoch: "e", messages: [new { role = "user", content = "first" }]);
        Assert.Equal("first", Assert.Single((await chat).Messages).Content);
        Assert.Equal(2, client.CurrentPlan("chat")?.Revision);
    }

    [Theory]
    [InlineData("other", "default")]
    [InlineData("chat", "foreign-profile")]
    public async Task SummaryCannotSelectAForeignSessionOrProfile(string id, string profile)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var report = client.ResumeSummaryAsync("chat", Token);
        await peer.ResultAsync(await peer.RequestAsync("session.resume"), new
        {
            session_id = id, subscription_id = "sub", replay_epoch = "e",
            revision = 4, last_sequence = 1, execution_generation = 2,
            info = new { profile_id = profile },
            todo_state = new { revision = 2, todos = new[] { new { id = "a", status = "pending", content = "private" } } }
        });
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => report);
        Assert.DoesNotContain("private", error.ToString());
        Assert.Throws<InvalidOperationException>(() => client.CurrentPlan(id));
    }

    [Fact]
    public async Task PlansResumeSkipMalformedAndStaleUpdatesAndAcceptAnExplicitClear()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var events = Channel.CreateUnbounded<GatewayEvent>();
        client.Received += ev => events.Writer.TryWrite(ev);
        var resume = client.ResumeAsync("chat", Token);
        var rows = new object[]
        {
            new { id = "build", content = "Build", status = "in_progress" },
            new { id = "test", content = "Run checks", status = "pending", parent = "build" }
        };
        await peer.ResultAsync(await peer.RequestAsync("session.resume"), new
        {
            session_id = "chat", subscription_id = "sub", replay_epoch = "e",
            last_sequence = 0, execution_generation = 1, revision = 2,
            todo_state = new { revision = 6, todos = rows }, info = new { title = "Project" }
        });
        var plan = Assert.IsType<GatewayTodoState>((await resume).TodoState);
        Assert.Equal(6, plan.Revision);
        Assert.Equal(new GatewayTodo("test", "Run checks", "pending", "build"), plan.Todos[1]);
        Task Send(int seq, int revision, object[] todos) => peer.EventAsync(new
        {
            type = "todo.updated", session_id = "chat", replay_epoch = "e", seq,
            payload = new { revision, todos }
        });
        await Send(1, 5, []);
        await Send(2, 7, [new { id = "bad", status = "unknown" }]);
        await Send(3, 8, rows);
        await Send(4, 9, []);
        var update = await events.Reader.ReadAsync(Token);
        Assert.Equal(3, update.Sequence);
        Assert.Equal(plan.Todos, Assert.IsType<GatewayTodoState>(update.TodoState).Todos);
        var clear = Assert.IsType<GatewayTodoState>((await events.Reader.ReadAsync(Token)).TodoState);
        Assert.Equal(9, clear.Revision);
        Assert.Empty(clear.Todos);
        Assert.Same(clear, client.CurrentPlan("chat"));
    }

    [Fact]
    public async Task AReplayedClearSurvivesAStaleResumeButANewOwnerEstablishesItsOwnPlan()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var events = Channel.CreateUnbounded<GatewayEvent>();
        client.Received += ev => events.Writer.TryWrite(ev);
        await peer.MountAsync(client);
        await peer.EventAsync(new
        {
            type = "todo.updated", session_id = "chat", replay_epoch = "epoch", seq = 1,
            payload = new { revision = 4, todos = Array.Empty<int>() }
        });
        Assert.Equal(4, (await events.Reader.ReadAsync(Token)).TodoState?.Revision);
        async Task<GatewayTodoState> ResumeAsync(string epoch)
        {
            var resume = client.ResumeAsync("chat", Token);
            await peer.ResultAsync(await peer.RequestAsync("session.resume"), new
            {
                session_id = "chat", subscription_id = "sub", replay_epoch = epoch,
                last_sequence = 1, execution_generation = 1, revision = 2,
                todo_state = new { revision = 1, todos = new[] { new { id = "a", content = "A", status = "pending" } } }
            });
            return Assert.IsType<GatewayTodoState>((await resume).TodoState);
        }
        Assert.Empty((await ResumeAsync("epoch")).Todos);
        Assert.Single((await ResumeAsync("replacement")).Todos);
    }

    [Fact]
    public void EmptyInitialPlansAreAbsentAndMissingOrCyclicParentsCannotHideTasks()
    {
        Assert.Null(GatewayTodoState.Parse(JsonSerializer.SerializeToElement(new { revision = 0, todos = Array.Empty<int>() })));
        var data = JsonSerializer.SerializeToElement(new
        {
            revision = 2,
            todos = new[]
            {
                new { id = "a", content = "A", status = "pending", parent = "b" },
                new { id = "b", content = "B", status = "completed", parent = "a" },
                new { id = "c", content = "C", status = "cancelled", parent = "missing" }
            }
        });
        var todos = Assert.IsType<GatewayTodoState>(GatewayTodoState.Parse(data)).Todos;
        Assert.Equal(3, todos.Count);
        Assert.Null(todos[2].Parent);
        Assert.Single(todos.Take(2), row => row.Parent == null);
    }
}
