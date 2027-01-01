using System.Text.Json;
using Hermes.Application;
using Hermes.Core;
using Hermes.Gateway;
using Socket = Hermes.SessionServer.Tests.SideQuestionTests.Socket;

namespace Hermes.SessionServer.Tests;

public sealed class BackgroundTaskTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;
    static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    static Task Await(TaskCompletionSource signal) => signal.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);

    static string ProjectChat(LocalApi api, string source = "gui") =>
        api.Registry.Create("test", null, api.Workspace, source, null, null).Id;

    static Task<JsonElement> Start(GatewayClient client, string id, string text = "read the project") =>
        client.RequestAsync("prompt.background", new { session_id = id, text }, Token);

    static async Task Refused(GatewayClient client, string reason, object request, string method = "prompt.background")
    {
        var problem = await Assert.ThrowsAsync<GatewayRpcException>(() => client.RequestAsync(method, request, Token));
        Assert.Equal(reason, problem.Message);
        Assert.DoesNotContain("private", problem.ToString());
    }

    [Theory]
    [InlineData("background", false)]
    [InlineData("review", false)]
    [InlineData("background", true)]
    [InlineData("review", true)]
    public async Task PrivateAnswerOnlyReachesTheRequestingSocketWithoutTranscriptOrReplay(string mode, bool fail)
    {
        await using var api = new LocalApi();
        var release = Signal();
        api.Provider.Script = async call =>
        {
            await release.Task.WaitAsync(call.Token);
            call.Delta("private partial");
            if (fail) throw new InvalidOperationException("private diagnostic");
            return new("assistant", "private answer", Reasoning: "private reasoning");
        };
        await api.StartAsync(true, allowBackground: true);
        var id = ProjectChat(api);
        api.Host.Store.AppendBatch(id, [new("user", "earlier request"), new("assistant", "earlier response")]);
        using var owner = new Socket();
        using var observer = new Socket();
        var before = await owner.Mount(api, id);
        await observer.Mount(api, id);
        var accepted = await owner.Call("prompt.background", new
        {
            session_id = id, mode, text = mode == "review" ? "" : "private question",
            subscription_id = before.GetProperty("subscription_id").GetString()
        });
        var task = accepted.GetProperty("task_id").GetString();
        Assert.NotNull(task);
        Assert.StartsWith("bg_", task);
        Assert.True(Guid.TryParseExact(task[3..], "N", out _));
        Assert.Equal(mode, accepted.GetProperty("mode").GetString());
        release.SetResult();
        var frame = (await owner.Next()).GetProperty("params");
        Assert.Equal("background.complete", frame.GetProperty("type").GetString());
        Assert.Equal(id, frame.GetProperty("session_id").GetString());
        foreach (var key in new[] { "replay_epoch", "subscription_id", "authority_epoch" })
            Assert.Equal(before.GetProperty(key).GetRawText(), frame.GetProperty(key).GetRawText());
        foreach (var key in new[] { "seq", "execution_generation", "admission_id" })
            Assert.False(frame.TryGetProperty(key, out _));
        var payload = frame.GetProperty("payload");
        Assert.Equal(task, payload.GetProperty("task_id").GetString());
        Assert.Equal(mode, payload.GetProperty("mode").GetString());
        var text = payload.GetProperty("text").GetString();
        if (fail) Assert.StartsWith("error:", text);
        else Assert.Equal("private answer", text);
        foreach (var hidden in new[] { "private partial", "private reasoning", "private diagnostic", "private question" })
            Assert.DoesNotContain(hidden, frame.GetRawText());
        // A broadcast would be queued before this ping, including on an untyped socket.
        Assert.True((await observer.Call("ping", new { })).GetProperty("pong").GetBoolean());
        var replay = await observer.Call("session.events.since", new { session_id = id, last_sequence = 0 });
        Assert.Empty(replay.GetProperty("events").EnumerateArray());
        var after = await owner.Call("session.resume", new { session_id = id });
        foreach (var key in new[] { "revision", "execution_generation", "last_sequence", "messages", "pending", "prompts", "running" })
            Assert.Equal(before.GetProperty(key).GetRawText(), after.GetProperty(key).GetRawText());
        Assert.DoesNotContain("private", after.GetRawText());
        Assert.Equal(["earlier request", "earlier response"], api.Host.Store.Messages(id).Select(m => m.Content));
        Assert.Empty(api.Host.Store.SideJobs(id));
        Assert.Null(api.Host.Store.SideJob(id, task[3..]));
        var call = Assert.Single(api.Provider.Calls);
        Assert.Equal(["read_file", "search_files"], call.Tools.Select(t => t.Name).Order());
        Assert.DoesNotContain(call.Messages, m => m.Content.Contains("private-instructions"));
        Assert.Equal(mode == "review", call.Messages.Any(m => m.Content.Contains("earlier response")));
    }

    [Fact]
    public async Task PrivateTaskSurvivesAParentGenerationAndAnIndependentSideQuestion()
    {
        await using var api = new LocalApi();
        var started = Signal();
        var release = Signal();
        api.Provider.Script = async call =>
        {
            if (call.Tools.Count == 0) return new("assistant", "question result");
            if (call.Tools.Count != 2) return new("assistant", "ordinary result");
            started.TrySetResult();
            await release.Task.WaitAsync(call.Token);
            return new("assistant", "separate result");
        };
        await api.StartAsync(true, allowBackground: true);
        await using var owner = await api.ConnectAsync();
        var id = (await owner.CreateAsync(cancellationToken: Token)).Id;
        var events = new Events(owner);
        var request = owner.PrepareBackground(id, "check evidence");
        var work = owner.RunBackgroundAsync(request, Token);
        await Await(started);
        await owner.SubmitAsync(id, "ordinary question", cancellationToken: Token);
        Assert.Equal("ordinary result", (await events.NextAsync("message.complete")).Text);
        var side = await owner.AskSideQuestionAsync(id, "what was decided?", Token).WaitAsync(TimeSpan.FromSeconds(15), Token);
        Assert.Equal("question result", side.Text);
        api.Host.Pause.Engage("private reason");
        await Refused(owner, "dispatch_paused", new { session_id = id, text = "more" });
        release.SetResult();
        var answer = await work.WaitAsync(TimeSpan.FromSeconds(15), Token);
        Assert.Equal("separate result", answer.Text);
        Assert.True(answer.PrivateReply);
        Assert.False(answer.Review);
        Assert.Equal(["ordinary question", "ordinary result"], (await owner.ResumeAsync(id, Token)).Messages.Select(m => m.Content));
        Assert.DoesNotContain(api.Host.Store.Messages(id), m => m.Content.Contains("check evidence") || m.Content.Contains("separate result"));
        Assert.DoesNotContain(events.All, e => e.Type is "background.complete" or "btw.complete");
        Assert.Equal(3, api.Provider.Calls.Count);
    }

    [Fact]
    public async Task PrivateReviewAlongsideApprovalPreservesTheQueueAndIgnoresUncommittedInput()
    {
        await using var api = new LocalApi();
        await File.WriteAllTextAsync(Path.Combine(api.Workspace, "visible.md"), "project data", Token);
        api.Provider.Script = call => Task.FromResult(call.Tools.Count == 2
            ? call.Messages[^1].Role == "tool" ? new ChatMessage("assistant", "checked the project") :
                new("assistant", "", [new ToolCall("read", "read_file", """{"path":"visible.md"}""")])
            : call.Messages[^1].Role == "tool" ? new("assistant", "first done") :
                call.Messages[^1].Content == "later" ? new("assistant", "second done") :
                new("assistant", "", [new ToolCall("write", "write_file", """{"path":"unapproved.md","content":"new"}""")]));
        await api.StartAsync(true, allowDelegation: true, allowBackground: true);
        await using var client = await api.ConnectAsync();
        await using var observer = await api.ConnectAsync();
        var id = (await client.CreateAsync(cancellationToken: Token)).Id;
        var events = new Events(client);
        await client.SubmitAsync(id, "foreground", cancellationToken: Token);
        var prompt = (await events.NextAsync("approval.request")).Prompt!;
        var queued = await client.SubmitAsync(id, "later", cancellationToken: Token);
        var before = await observer.ResumeAsync(id, Token);
        Assert.True(client.SupportsBackgroundTasks);
        Assert.True(client.SupportsBackgroundReview);
        Assert.True(client.PrivateBackgroundReplies);
        var request = client.PrepareBackground(id, "check evidence", review: true);
        Assert.Equal(api.Workspace, request.Workspace);
        Assert.True(request.CanCancel);
        string? admitted = null;
        var answer = await client.RunBackgroundAsync(request, Token, task => admitted = task).WaitAsync(TimeSpan.FromSeconds(15), Token);
        Assert.True(answer.PrivateReply && answer.Review);
        Assert.False(answer.Silent);
        Assert.Equal(id, answer.SessionId);
        Assert.Equal(admitted, answer.TaskId);
        Assert.Equal("checked the project", answer.Text);
        var after = await observer.ResumeAsync(id, Token);
        Assert.Equal(before.LastSequence, after.LastSequence);
        Assert.Equal(before.ExecutionGeneration, after.ExecutionGeneration);
        Assert.Equal(prompt.Id, Assert.Single(after.Prompts).Id);
        Assert.Equal(before.Pending.Select(row => row.AdmissionId), after.Pending.Select(row => row.AdmissionId));
        Assert.Equal(queued.AdmissionId, Assert.Single(after.Pending, row => row.Status == "queued").AdmissionId);
        var side = api.Provider.Calls.Where(c => c.Tools.Count == 2).ToArray();
        Assert.Equal(2, side.Length);
        var evidence = side[0].Messages.Last(m => m.Role == "user").Content;
        Assert.Contains("foreground", evidence);
        Assert.DoesNotContain("unapproved.md", evidence);
        Assert.DoesNotContain("later", evidence);
        Assert.Contains("project data", side[1].Messages[^1].Content);
        Assert.DoesNotContain(events.All, e => e.Type == "background.complete");
        await client.RespondAsync(prompt, "deny", Token);
        Assert.Equal("first done", (await events.NextAsync("message.complete")).Text);
        Assert.Equal("second done", (await events.NextAsync("message.complete")).Text);
        Assert.False(File.Exists(Path.Combine(api.Workspace, "unapproved.md")));
        Assert.DoesNotContain(api.Host.Store.Messages(id), m => m.Content.Contains("checked the project") ||
            m.Content.Contains("project data") || m.Content.Contains("check evidence"));
    }

    [Fact]
    public async Task CancellingAMountedBackgroundTaskNeverInterruptsTheParent()
    {
        await using var api = new LocalApi();
        var release = Signal();
        var started = Signal();
        var stopped = Signal();
        api.Provider.Script = async call =>
        {
            if (call.Tools.Count == 2)
            {
                started.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, call.Token); }
                finally { stopped.TrySetResult(); }
                return new("assistant", "stale");
            }
            call.Delta("active");
            await release.Task.WaitAsync(call.Token);
            return new("assistant", "still running");
        };
        await api.StartAsync(true, allowBackground: true);
        await using var client = await api.ConnectAsync();
        var id = (await client.CreateAsync(cancellationToken: Token)).Id;
        var events = new Events(client);
        var active = await client.SubmitAsync(id, "ordinary input", cancellationToken: Token);
        await events.NextAsync("message.delta");
        var request = client.PrepareBackground(id, "check the project");
        var admitted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = client.RunBackgroundAsync(request, Token, id => admitted.SetResult(id));
        var task = await admitted.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        await Await(started);
        Assert.True(await client.CancelBackgroundAsync(request, task, Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(15), Token));
        await Await(stopped);
        Assert.False(api.Provider.Calls.First().Token.IsCancellationRequested);
        Assert.Equal("started", (await client.ReceiptAsync(active, Token)).Status);
        release.SetResult();
        Assert.Equal("still running", (await events.NextAsync("message.complete")).Text);
        Assert.Equal(["ordinary input", "still running"], (await client.ResumeAsync(id, Token)).Messages.Select(row => row.Content));
        Assert.DoesNotContain(api.Host.Store.Messages(id), m => m.Content.Contains("check the project"));
    }

    [Fact]
    public async Task OnlyTheExactRequesterCanCancelATaskAndNoCompletionFollowsItsReceipt()
    {
        await using var api = new LocalApi();
        var started = Signal();
        var stopped = Signal();
        api.Provider.Script = async call =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, call.Token); }
            finally { stopped.TrySetResult(); }
            return new("assistant", "stale result");
        };
        await api.StartAsync(true, allowBackground: true);
        var id = ProjectChat(api);
        using var owner = new Socket();
        var before = await owner.Mount(api, id);
        var subscription = before.GetProperty("subscription_id").GetString();
        var accepted = await owner.Call("prompt.background", new { session_id = id, text = "work", subscription_id = subscription });
        var task = accepted.GetProperty("task_id").GetString();
        await Await(started);
        await using var other = await api.ConnectAsync();
        var observer = await other.ResumeAsync(id, Token);
        var request = new { session_id = id, task_id = task, subscription_id = subscription };
        await Refused(other, "not_found", request, "prompt.cancel_background");
        await Refused(other, "not_found", new { session_id = id, task_id = task, subscription_id = observer.SubscriptionId },
            "prompt.cancel_background");
        await Refused(other, "background_busy", new { session_id = id, text = "second" });
        Assert.False(stopped.Task.IsCompleted);
        api.Host.Pause.Engage("private reason");
        var cancelled = await owner.Call("prompt.cancel_background", request);
        Assert.True(cancelled.GetProperty("cancelled").GetBoolean());
        Assert.Equal(task, cancelled.GetProperty("task_id").GetString());
        await Await(stopped);
        Assert.True(api.Host.Pause.Resume());
        Assert.True((await owner.Call("ping", new { })).GetProperty("pong").GetBoolean());
        var after = await owner.Call("session.resume", new { session_id = id });
        Assert.Equal(0, after.GetProperty("last_sequence").GetInt64());
        Assert.Empty(api.Host.Store.Messages(id));
        Assert.Single(api.Provider.Calls);
    }

    [Theory]
    [InlineData("detach")]
    [InlineData("remount")]
    [InlineData("rewind")]
    [InlineData("archive")]
    [InlineData("delete")]
    [InlineData("disconnect")]
    public async Task SubscriptionLossOrHistoryRevocationStopsTheTask(string action)
    {
        await using var api = new LocalApi();
        var started = Signal();
        var stopped = Signal();
        api.Provider.Script = async call =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, call.Token); }
            finally { stopped.TrySetResult(); }
            return new("assistant", "stale result");
        };
        await api.StartAsync(true, allowBackground: true);
        var id = ProjectChat(api);
        api.Host.Store.AppendBatch(id, [new("user", "prior input"), new("assistant", "prior response")]);
        await using var owner = await api.ConnectAsync();
        await using var observer = await api.ConnectAsync();
        var before = await owner.ResumeAsync(id, Token);
        await owner.RequestAsync("prompt.background", new { session_id = id, mode = "review", text = "" }, Token);
        await Await(started);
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
        await Await(stopped);
        Assert.Single(api.Provider.Calls);
        if (action != "delete")
        {
            var replay = await observer.RequestAsync("session.events.since", new { session_id = id, last_sequence = 0 }, Token);
            Assert.DoesNotContain("background.complete", replay.GetRawText());
            Assert.DoesNotContain("stale result", replay.GetRawText());
        }
    }

    [Fact]
    public async Task WorkIsBoundedAndAnUncooperativeProviderCannotKeepTheOwnerRunning()
    {
        await using var api = new LocalApi();
        var all = Signal();
        var release = Signal();
        var count = 0;
        api.Provider.Script = async _ =>
        {
            if (Interlocked.Increment(ref count) == 4) all.TrySetResult();
            await release.Task;
            return new("assistant", "unavailable after restart");
        };
        await api.StartAsync(true, allowBackground: true);
        await using var client = await api.ConnectAsync();
        var ids = new List<string>();
        for (var index = 0; index < 5; index++)
            ids.Add((await client.CreateAsync(cancellationToken: Token)).Id);
        try
        {
            for (var index = 0; index < 4; index++)
                await Start(client, ids[index]);
            await Await(all);
            await Refused(client, "background_busy", new { session_id = ids[4], text = "fifth" });
            await Refused(client, "background_busy", new { session_id = ids[0], text = "check", mode = "review" });
            Assert.Equal(4, api.Provider.Calls.Count);
            Assert.All(await client.ListAsync(cancellationToken: Token), chat => Assert.False(chat.IsRunning));
            await api.StartAsync(true, allowBackground: true).WaitAsync(TimeSpan.FromSeconds(15), Token);
            Assert.All(api.Provider.Calls, call => Assert.True(call.Token.IsCancellationRequested));
        }
        finally { release.TrySetResult(); }
        await using var other = await api.ConnectAsync();
        var after = await other.ResumeAsync(ids[0], Token);
        Assert.False(after.IsRunning);
        Assert.Empty(after.Messages);
        Assert.Empty(after.Pending);
        Assert.Equal(0, after.ExecutionGeneration);
        Assert.Equal(0, after.LastSequence);
        Assert.Equal(4, api.Provider.Calls.Count);
    }

    [Fact]
    public async Task InvalidInputOrAnUnauthorizedMountCannotStartWork()
    {
        await using var api = new LocalApi();
        await api.StartAsync(true, allowBackground: true);
        await using var owner = await api.ConnectAsync();
        await using var observer = await api.ConnectAsync();
        var chat = await owner.CreateAsync(cancellationToken: Token);
        var id = chat.Id;
        var input = new { session_id = id, text = "check" };
        await Refused(observer, "not_attached", input);
        await Refused(owner, "not_attached", new { session_id = id, text = "check", subscription_id = "old" });
        await Refused(owner, "profile_mismatch", new { session_id = id, text = "check", profile = "elsewhere" });
        await Refused(owner, "not_found", new { session_id = api.Host.CreateChat("private").Id, text = "check" });
        await Refused(owner, "not_found", new { session_id = api.Registry.Create().Id, text = "check" });
        var job = ProjectChat(api, "cron");
        await owner.ResumeAsync(job, Token);
        await Refused(owner, "permission_denied", new { session_id = job, text = "check" });
        await Refused(owner, "background_unavailable", new { session_id = id, mode = "review", text = "" });
        foreach (var text in new[] { "", " ", "hidden\0text", "@file:notes.md", new string('x', 4001), new string('漢', 3000) })
            await Refused(owner, "invalid_params", new { session_id = id, text });
        await Refused(owner, "invalid_params", new { session_id = id, mode = "other", text = "check" });
        await Refused(owner, "invalid_params", new { session_id = id, mode = "review" });
        await Refused(owner, "invalid_params", new { session_id = id, text = "check", attachments = Array.Empty<object>() });
        await Refused(owner, "invalid_params", new { session_id = id, text = "check", cwd = api.Host.Profile.Home });
        await Refused(owner, "invalid_params", new { session_id = id, text = "check", model = "other" });
        api.Host.Pause.Engage("private reason");
        await Refused(owner, "dispatch_paused", input);
        Assert.True(api.Host.Pause.Resume());
        api.Registry.Update(id, null, null, true);
        await Refused(owner, "session_archived", input);
        api.Registry.Update(id, null, null, false);
        api.Host.Store.SetWorkspace(id, null);
        await Refused(owner, "not_found", input);
        Assert.Empty(api.Provider.Calls);
    }

    [Fact]
    public async Task RechecksLocalProjectAndToolsAtAdmission()
    {
        await using var api = new LocalApi();
        await api.StartAsync(true, allowBackground: true);
        await using var owner = await api.ConnectAsync();
        var id = (await owner.CreateAsync(cancellationToken: Token)).Id;
        var input = new { session_id = id, text = "check" };
        var settings = api.Host.Settings;
        foreach (var narrowed in new[]
        {
            settings with { DisabledToolsets = Toolset.Files },
            settings with { Ssh = new("example.invalid", "test") },
            settings with { Docker = new("alpine") }
        })
        {
            api.Host.Configure(narrowed);
            await Refused(owner, "background_unavailable", input);
        }
        api.Host.Configure(settings);
        if (!OperatingSystem.IsWindows())
        {
            Directory.Move(api.Workspace, Path.Combine(api.Root.FullName, "moved"));
            await Refused(owner, "background_unavailable", input);
            Directory.CreateDirectory(api.Workspace);
            await Refused(owner, "background_unavailable", input);
            Directory.Delete(api.Workspace);
            Directory.CreateSymbolicLink(api.Workspace, api.Host.Profile.Home);
            await Refused(owner, "background_unavailable", input);
        }
        Assert.Empty(api.Provider.Calls);
    }

    [Fact]
    public async Task AReplacedProjectWithholdsEvenALateProviderAnswer()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var api = new LocalApi();
        var started = Signal();
        var release = Signal();
        api.Provider.Script = async call =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(call.Token);
            return new("assistant", "private answer from the old project");
        };
        await api.StartAsync(true, allowBackground: true);
        var id = ProjectChat(api);
        using var owner = new Socket();
        await owner.Mount(api, id);
        await owner.Call("prompt.background", new { session_id = id, text = "read project" });
        await Await(started);
        Directory.Move(api.Workspace, Path.Combine(api.Root.FullName, "moved"));
        Directory.CreateDirectory(api.Workspace);
        release.SetResult();
        var completion = (await owner.Next()).GetProperty("params");
        Assert.Equal("background.complete", completion.GetProperty("type").GetString());
        Assert.StartsWith("error:", completion.GetProperty("payload").GetProperty("text").GetString());
        Assert.DoesNotContain("private", completion.GetRawText());
        Assert.Empty(api.Host.Store.Messages(id));
    }
}
