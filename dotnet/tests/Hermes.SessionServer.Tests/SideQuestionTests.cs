using System.Net.WebSockets;
using System.Text.Json;
using Hermes.Core;
using Hermes.Gateway;

namespace Hermes.SessionServer.Tests;

public sealed class SideQuestionTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    static async Task Refused(GatewayClient client, string reason, object input)
    {
        var error = await Assert.ThrowsAsync<GatewayRpcException>(() => client.RequestAsync("prompt.btw", input, Token));
        Assert.Equal(reason, error.Message);
        Assert.DoesNotContain("private", error.ToString());
    }

    // Observe the actual frames on both sockets. A typed client may silently
    // discard an answer that does not belong to one of its own requests.
    internal sealed class Socket : IDisposable
    {
        readonly ClientWebSocket _socket = new();
        int _id;

        internal async Task<JsonElement> Mount(LocalApi api, string id)
        {
            var grant = await GatewayClient.GetNativeGrantAsync(api.Origin, LocalApi.Token, Token);
            _socket.Options.AddSubProtocol("hermes-gateway-v1");
            _socket.Options.AddSubProtocol("hermes-gateway-ticket." + grant.GetProperty("ticket").GetString());
            await _socket.ConnectAsync(new Uri(grant.GetProperty("url").GetString()!), Token);
            Assert.Equal("gateway.ready", (await Next()).GetProperty("params").GetProperty("type").GetString());
            return await Call("session.resume", new { session_id = id });
        }

        internal async Task<JsonElement> Call(string method, object parameters, string? refusal = null, bool skipEvents = false)
        {
            var id = ++_id;
            await _socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id, method, @params = parameters }),
                WebSocketMessageType.Text, true, Token);
            var response = await Next();
            while (skipEvents && !response.TryGetProperty("id", out _)) response = await Next();
            Assert.Equal(id, response.GetProperty("id").GetInt32());
            if (refusal == null) return response.GetProperty("result");
            Assert.Equal(refusal, response.GetProperty("error").GetProperty("message").GetString());
            return response.GetProperty("error");
        }

        internal async Task<JsonElement> Next()
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var bytes = new byte[128 * 1024];
            var length = 0;
            while (true)
            {
                var part = await _socket.ReceiveAsync(bytes.AsMemory(length), timeout.Token);
                Assert.Equal(WebSocketMessageType.Text, part.MessageType);
                length += part.Count;
                if (part.EndOfMessage) break;
                Assert.True(length < bytes.Length);
            }
            return JsonSerializer.Deserialize<JsonElement>(bytes.AsSpan(0, length));
        }

        public void Dispose() => _socket.Dispose();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrivateCompletionReachesOnlyTheOriginalSocketWithoutEnteringHistory(bool fail)
    {
        await using var api = new LocalApi();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Provider.Script = async call =>
        {
            await release.Task.WaitAsync(call.Token);
            call.Delta("private draft");
            if (fail) throw new InvalidOperationException("private diagnostic");
            return new("assistant", "private answer");
        };
        await api.StartAsync();
        var id = api.Registry.Create().Id;
        api.Host.Store.AppendBatch(id, [new("user", "committed question"), new("assistant", "saved answer")]);
        using var owner = new Socket();
        using var observer = new Socket();
        var before = await owner.Mount(api, id);
        await observer.Mount(api, id);
        var receipt = await owner.Call("prompt.btw", new { session_id = id, text = "private question" });
        var task = receipt.GetProperty("task_id").GetString();
        Assert.StartsWith("btw_", task);
        release.SetResult();
        var frame = (await owner.Next()).GetProperty("params");
        Assert.Equal("btw.complete", frame.GetProperty("type").GetString());
        Assert.Equal(id, frame.GetProperty("session_id").GetString());
        foreach (var key in new[] { "replay_epoch", "subscription_id", "authority_epoch" })
            Assert.Equal(before.GetProperty(key).GetRawText(), frame.GetProperty(key).GetRawText());
        foreach (var key in new[] { "seq", "execution_generation", "admission_id" })
            Assert.False(frame.TryGetProperty(key, out _));
        var payload = frame.GetProperty("payload");
        Assert.Equal(task, payload.GetProperty("task_id").GetString());
        Assert.Equal("private question", payload.GetProperty("question").GetString());
        var text = payload.GetProperty("text").GetString();
        if (fail) Assert.StartsWith("error:", text);
        else Assert.Equal("private answer", text);
        Assert.DoesNotContain("private diagnostic", frame.GetRawText());
        Assert.DoesNotContain("private draft", frame.GetRawText());
        // A shared delivery would appear ahead of this ping on the second socket.
        Assert.True((await observer.Call("ping", new { })).GetProperty("pong").GetBoolean());
        var replay = await observer.Call("session.events.since", new { session_id = id, last_sequence = 0 });
        Assert.Empty(replay.GetProperty("events").EnumerateArray());
        var after = await owner.Call("session.resume", new { session_id = id });
        foreach (var key in new[] { "revision", "execution_generation", "last_sequence", "messages", "pending", "prompts", "running" })
            Assert.Equal(before.GetProperty(key).GetRawText(), after.GetProperty(key).GetRawText());
        Assert.DoesNotContain("private", after.GetRawText());
        var stored = api.Host.Store.Get(id)!;
        Assert.Equal(10, stored.InputTokens);
        Assert.Equal(5, stored.OutputTokens);
        Assert.Equal(2, stored.MessageCount);
        Assert.DoesNotContain(api.Host.Store.Messages(id), m => m.Content.Contains("private"));
        var call = Assert.Single(api.Provider.Calls);
        Assert.Empty(call.Tools);
        Assert.Contains("committed question", call.Messages[^1].Content);
        Assert.Contains("saved answer", call.Messages[^1].Content);
        Assert.DoesNotContain(call.Messages, m => m.Content.Contains("private-instructions"));
    }

    [Fact]
    public async Task AdmissionRequiresADirectActiveMountedChatAndPlainText()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var owner = await api.ConnectAsync();
        await using var other = await api.ConnectAsync();
        var id = (await owner.CreateAsync(cancellationToken: Token)).Id;
        var input = new { session_id = id, text = "anything" };
        var job = api.Registry.CreateJob("job", Guid.NewGuid().ToString("N"));
        await owner.ResumeAsync(job.Id, Token);
        await Refused(owner, "permission_denied", new { session_id = job.Id, text = "anything" });
        await Refused(other, "not_attached", input);
        await Refused(owner, "not_found", new { session_id = api.Host.CreateChat("private").Id, text = "anything" });
        await Refused(owner, "profile_mismatch", new { session_id = id, text = "anything", profile = "unrelated" });
        foreach (var text in new[] { "", " ", "hidden\0text", "@file:notes.md", new string('a', 4001), new string('漢', 3000) })
            await Refused(owner, "invalid_params", new { session_id = id, text });
        await Refused(owner, "invalid_params", new { session_id = id, text = "anything", attachments = Array.Empty<object>() });
        await Refused(owner, "invalid_params", new { session_id = id, text = "anything", model = "different" });
        api.Host.Pause.Engage("private reason");
        await Refused(owner, "dispatch_paused", input);
        Assert.True(api.Host.Pause.Resume());
        api.Registry.Update(id, null, null, true);
        await Refused(owner, "session_archived", input);
        api.Registry.Update(id, null, null, false);
        api.Host.Store.SetWorkspace(id, api.Workspace);
        await Refused(owner, "not_found", input);
        Assert.Empty(api.Provider.Calls);
    }

    [Fact]
    public async Task ColdAnswerSurvivesANewParentGenerationButKeepsItsOriginalSnapshot()
    {
        await using var api = new LocalApi();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Provider.Script = async call =>
        {
            if (call.Messages[^1].Content == "normal input") return new("assistant", "parent response");
            started.TrySetResult();
            await release.Task.WaitAsync(call.Token);
            return new("assistant", "private response");
        };
        await api.StartAsync();
        await using var owner = await api.ConnectAsync();
        Assert.True(owner.SupportsSideQuestions);
        Assert.True(owner.PrivateSideReplies);
        var id = (await owner.CreateAsync(cancellationToken: Token)).Id;
        var events = new Events(owner);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var pending = owner.AskSideQuestionAsync(id, "cold question", limit.Token);
        await started.Task.WaitAsync(limit.Token);
        var sent = await owner.SubmitAsync(id, "normal input", "parent", Token);
        Assert.Equal("started", sent.Status);
        Assert.Equal("parent response", (await events.NextAsync("message.complete")).Text);
        release.SetResult();
        var side = await pending;
        Assert.Equal(id, side.SessionId);
        Assert.Equal("cold question", side.Question);
        Assert.Equal("private response", side.Text);
        Assert.StartsWith("btw_", side.TaskId);
        Assert.DoesNotContain(events.All, e => e.Type == "btw.complete");
        var snapshot = await owner.ResumeAsync(id, Token);
        Assert.Equal(1, snapshot.ExecutionGeneration);
        Assert.Equal(["normal input", "parent response"], snapshot.Messages.Select(m => m.Content));
        Assert.Empty(snapshot.Pending);
        var calls = api.Provider.Calls.ToArray();
        Assert.Equal(2, calls.Length);
        Assert.DoesNotContain(calls[0].Messages, m => m.Content.Contains("normal input"));
        Assert.DoesNotContain(calls[1].Messages, m => m.Content.Contains("cold question"));
        Assert.Equal("completed", (await owner.ReceiptAsync(sent, Token)).Outcome);
    }

    [Fact]
    public async Task PendingApprovalAndWaitingInputsSurviveWorkspaceSideQuestions()
    {
        await using var api = new LocalApi();
        api.Provider.Script = call => Task.FromResult(call.Tools.Count == 0 ? new ChatMessage("assistant", "side result") :
            call.Messages[^1].Role == "tool" ? new("assistant", "first done") :
            call.Messages[^1].Content == "held input" ? new("assistant", "second done") :
            new("assistant", "", [new ToolCall("write-id", "write_file", """{"path":"notes.md","content":"unapproved"}""")]));
        await api.StartAsync(enableWorkspace: true, allowDelegation: true);
        await using var owner = await api.ConnectAsync();
        await using var observer = await api.ConnectAsync();
        var id = (await owner.CreateAsync(cancellationToken: Token)).Id;
        var events = new Events(owner);
        await owner.SubmitAsync(id, "first input", cancellationToken: Token);
        var prompt = (await events.NextAsync("approval.request")).Prompt!;
        var queued = await owner.SubmitAsync(id, "held input", cancellationToken: Token);
        var before = await observer.ResumeAsync(id, Token);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var reply = await owner.AskSideQuestionAsync(id, "what is happening?", limit.Token);
        Assert.Equal("side result", reply.Text);
        var after = await observer.ResumeAsync(id, Token);
        Assert.Equal(before.ExecutionGeneration, after.ExecutionGeneration);
        Assert.Equal(before.LastSequence, after.LastSequence);
        Assert.Equal(prompt.Id, Assert.Single(after.Prompts).Id);
        Assert.Equal(before.Pending.Select(p => p.AdmissionId), after.Pending.Select(p => p.AdmissionId));
        Assert.Equal(queued.AdmissionId, Assert.Single(after.Pending, p => p.Status == "queued").AdmissionId);
        var side = Assert.Single(api.Provider.Calls, c => c.Tools.Count == 0);
        var body = side.Messages[^1].Content;
        Assert.Contains("first input", body);
        Assert.DoesNotContain("notes.md", body);
        Assert.DoesNotContain("held input", body);
        Assert.DoesNotContain("private-instructions", body);
        await owner.RespondAsync(prompt, "deny", Token);
        Assert.Equal("first done", (await events.NextAsync("message.complete")).Text);
        Assert.Equal("second done", (await events.NextAsync("message.complete")).Text);
        Assert.False(File.Exists(Path.Combine(api.Workspace, "notes.md")));
        Assert.DoesNotContain(api.Host.Store.Messages(id), m => m.Content.Contains("side result"));
    }

    [Fact]
    public async Task CapacityIsIndependentOfParentTurnsAndShutdownDoesNotWaitForAnUncooperativeProvider()
    {
        await using var api = new LocalApi();
        var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        api.Provider.Script = async _ =>
        {
            if (Interlocked.Increment(ref started) == 4) all.TrySetResult();
            await release.Task;
            return new("assistant", "stale side answer");
        };
        await api.StartAsync();
        await using var owner = await api.ConnectAsync();
        await using var observer = await api.ConnectAsync();
        var ids = new List<string>();
        for (var index = 0; index < 5; index++)
            ids.Add((await owner.CreateAsync(cancellationToken: Token)).Id);
        object Input(int index) => new { session_id = ids[index], text = "background question" };
        try
        {
            await owner.RequestAsync("prompt.btw", Input(0), Token);
            await observer.ResumeAsync(ids[0], Token);
            await Refused(observer, "side_question_busy", Input(0));
            for (var index = 1; index < 4; index++)
                await owner.RequestAsync("prompt.btw", Input(index), Token);
            await all.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            await Refused(owner, "side_question_busy", Input(4));
            Assert.Equal(4, api.Provider.Calls.Count);
            Assert.All(await observer.ListAsync(cancellationToken: Token), chat => Assert.False(chat.IsRunning));
            await api.StartAsync().WaitAsync(TimeSpan.FromSeconds(15), Token);
            Assert.All(api.Provider.Calls, call => Assert.True(call.Token.IsCancellationRequested));
        }
        finally { release.TrySetResult(); }
        await using var reconnected = await api.ConnectAsync();
        var fresh = await reconnected.ResumeAsync(ids[0], Token);
        Assert.False(fresh.IsRunning);
        Assert.Empty(fresh.Messages);
        Assert.Empty(fresh.Pending);
        Assert.Equal(0, fresh.ExecutionGeneration);
        Assert.Equal(0, fresh.LastSequence);
        Assert.Equal(4, api.Provider.Calls.Count);
    }

    [Theory]
    [InlineData("detach")]
    [InlineData("remount")]
    [InlineData("rewind")]
    [InlineData("archive")]
    [InlineData("delete")]
    [InlineData("disconnect")]
    public async Task ChangingTheOwnersMountOrRevokingHistoryCancelsAnInProgressAnswer(string action)
    {
        await using var api = new LocalApi();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Provider.Script = async call =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, call.Token); }
            finally { stopped.TrySetResult(); }
            return new("assistant", "unreachable");
        };
        await api.StartAsync();
        var id = api.Registry.Create().Id;
        api.Host.Store.AppendBatch(id, [new("user", "prior input"), new("assistant", "prior output")]);
        await using var owner = await api.ConnectAsync();
        await using var observer = await api.ConnectAsync();
        var before = await owner.ResumeAsync(id, Token);
        await owner.RequestAsync("prompt.btw", new { session_id = id, text = "ask" }, Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        await observer.ResumeAsync(id, Token);
        Assert.False(stopped.Task.IsCompleted);
        switch (action)
        {
            case "detach":
                await owner.RequestAsync("session.detach", new { session_id = id, subscription_id = before.SubscriptionId }, Token);
                break;
            case "remount":
                await owner.ResumeAsync(id, Token);
                break;
            case "rewind":
                var cut = await observer.PrepareRewindAsync(id, cancellationToken: Token);
                Assert.NotNull(cut);
                await observer.RewindAsync(cut, Token);
                break;
            case "archive":
                api.Registry.Update(id, null, null, true);
                break;
            case "delete":
                api.Registry.Delete(id);
                break;
            case "disconnect":
                await owner.ReconnectAsync(Token);
                break;
        }
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        Assert.Single(api.Provider.Calls);
        if (action != "delete")
        {
            var replay = await observer.RequestAsync("session.events.since", new { session_id = id, last_sequence = 0 }, Token);
            Assert.DoesNotContain("btw.complete", replay.GetRawText());
        }
    }

    [Fact]
    public async Task AnAdmittedQuestionCanFinishDuringPauseButNewQuestionsRemainBlocked()
    {
        await using var api = new LocalApi();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Provider.Script = async call =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(call.Token);
            return new("assistant", "already admitted");
        };
        await api.StartAsync();
        await using var owner = await api.ConnectAsync();
        var id = (await owner.CreateAsync(cancellationToken: Token)).Id;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var pending = owner.AskSideQuestionAsync(id, "first", limit.Token);
        await started.Task.WaitAsync(limit.Token);
        api.Host.Pause.Engage("private reason", global: true);
        release.SetResult();
        Assert.Equal("already admitted", (await pending).Text);
        await Refused(owner, "dispatch_paused", new { session_id = id, text = "second" });
        Assert.Single(api.Provider.Calls);
        Assert.Empty(api.Host.Store.Messages(id));
    }
}
