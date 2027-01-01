using System.Net;
using System.Text.Json;
using Hermes.Gateway;
using static System.Net.HttpStatusCode;
using static Hermes.Server.Tests.ApiFixture;

namespace Hermes.Server.Tests;

public sealed partial class RunQueueTests
{
    private const string Runs = "/v1/runs";
    private static TimeSpan Budget => TimeSpan.FromSeconds(15);

    private static string PathOf(JsonElement run) => Runs + "/" + run.GetProperty("run_id").GetString();
    private static string Session(JsonElement run) => run.GetProperty("session_id").GetString()!;
    private static string? Field(JsonElement run, string name) => run.GetProperty(name).GetString();
    private static Task<JsonElement> Submit(ApiFixture api, string session, string input, string? policy,
        string? retry = null, HttpStatusCode expected = Accepted) =>
        api.SendAsync(HttpMethod.Post, Runs, new { input, if_busy = policy, session_id = session }, expected, retry);

    private static async Task<JsonElement> Hold(ApiFixture api)
    {
        await api.StartAsync();
        var run = await api.SendAsync(HttpMethod.Post, Runs, new { input = "hold", if_busy = "queue" }, Accepted);
        Assert.Equal("started", Field(run, "delivery"));
        await api.Provider.Paused.Task.WaitAsync(Budget, Token);
        return run;
    }

    private static async Task<JsonElement[]> Events(ApiFixture api, JsonElement run, int? cursor = null, HttpStatusCode expected = OK)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, PathOf(run) + "/events");
        if (cursor != null) request.Headers.Add("Last-Event-ID", cursor.ToString());
        using var response = await api.Client.SendAsync(request, Token).WaitAsync(Budget, Token);
        Assert.Equal(expected, response.StatusCode);
        return StreamingTests.Parse(await response.Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public async Task DefaultQueuesAndDetachedStreamReconnectsAcrossPromotionAndRestart()
    {
        await using var api = new ApiFixture();
        var head = await Hold(api);
        var session = Session(head);
        var child = await api.SendAsync(HttpMethod.Post, Runs, new { input = "later" }, Accepted, "default", session);
        Assert.False(child.TryGetProperty("delivery", out _));
        var active = await api.SendAsync(HttpMethod.Get, PathOf(child));
        Assert.False(active.TryGetProperty("delivery", out _));
        Assert.Equal("queued", Field(active, "status"));
        using (var stream = await api.Client.GetStreamAsync(PathOf(child) + "/events", Token))
        using (var reader = new StreamReader(stream))
        {
            Assert.Equal("id: 1", await reader.ReadLineAsync(Token));
            Assert.Contains("run.queued", await reader.ReadLineAsync(Token));
        }

        var retry = await Submit(api, session, "later", null, "default");
        Assert.True(retry.GetProperty("replayed").GetBoolean());
        Assert.Equal(PathOf(child), PathOf(retry));
        Assert.Equal("queued", Field(retry, "status"));
        await api.SendAsync(HttpMethod.Post, PathOf(child) + "/steer", new { input = "pending" }, Conflict);
        await api.SendAsync(HttpMethod.Delete, "/api/sessions/" + session, expected: Conflict);
        await Events(api, child, 2, BadRequest);
        Assert.Single(api.Provider.Calls);
        api.Provider.Release.TrySetResult();

        var replay = await Events(api, child, 1);
        Assert.Equal("run.started", Field(replay[0], "event"));
        Assert.Equal(2, replay[0].GetProperty("seq").GetInt32());
        Assert.Equal("run.completed", Field(replay[^1], "event"));
        Assert.Equal("hello later", Field(replay[^1], "output"));
        Assert.Equal(2, api.Provider.Calls.Count);
        await api.StopAsync();
        await api.StartAsync();
        var after = await Events(api, child, 2);
        Assert.Equal("hello later", string.Concat(after[..^1].Select(row => Field(row, "delta"))));
        Assert.Equal(replay[^1].GetProperty("seq").GetInt32(), after[^1].GetProperty("seq").GetInt32());
        Assert.Empty(await Events(api, child, after[^1].GetProperty("seq").GetInt32(), NoContent));
        Assert.Equal("completed", Field(await Submit(api, session, "later", null, "default"), "status"));
        Assert.Equal(2, api.Provider.Calls.Count);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("cancel")]
    public async Task WithdrawalDoesNotStartOrStopEitherNeighbor(string action)
    {
        await using var api = new ApiFixture();
        var head = await Hold(api);
        string session = Session(head);
        var removed = await Submit(api, session, "withdraw", "queue", "withdraw");
        Assert.Equal("queued", Field(removed, "delivery"));
        var next = await Submit(api, session, "next", "queue");
        var withdrawn = await api.SendAsync(HttpMethod.Post, PathOf(removed) + "/" + action);
        Assert.Equal("cancelled", Field(withdrawn, "status"));
        Assert.Equal("withdrawn", Field(withdrawn, "reason"));
        foreach (var run in new[] { removed, head })
        {
            var refusal = await api.SendAsync(HttpMethod.Post, PathOf(run) + "/cancel", expected: Conflict);
            Assert.Equal("run_not_cancellable", Field(refusal.GetProperty("error"), "code"));
        }
        var events = await Events(api, removed);
        Assert.Equal(["run.queued", "run.cancelled"], events.Select(row => Field(row, "event")));
        Assert.Equal("withdrawn", Field(events[^1], "reason"));
        Assert.False(api.Provider.Cancelled.Task.IsCompleted);
        api.Provider.Release.TrySetResult();
        Assert.Equal("hello next", Field((await Events(api, next))[^1], "output"));
        var retry = await Submit(api, session, "withdraw", "queue", "withdraw");
        Assert.Equal("cancelled", Field(retry, "status"));
        Assert.Equal(PathOf(removed), PathOf(retry));
        Assert.Equal(["hold", "next"], api.Provider.Calls.Select(call => call[^1].Content));
    }

    [Fact]
    public async Task InterruptKeepsFifoOrderAndConcurrentRetriesNeverInterruptTheSuccessor()
    {
        await using var api = new ApiFixture();
        var head = await Hold(api);
        string session = Session(head);
        var secondReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Provider.PauseWhen = text =>
        {
            if (!text.EndsWith("second", StringComparison.Ordinal)) return false;
            secondReady.TrySetResult();
            return true;
        };
        var second = await Submit(api, session, "second", "queue");
        var third = await Submit(api, session, "third", "interrupt", "replace");
        Assert.Equal("interrupted", Field(third, "delivery"));
        await api.Provider.Cancelled.Task.WaitAsync(Budget, Token);
        await secondReady.Task.WaitAsync(Budget, Token);
        Assert.Equal("run.cancelled", Field((await Events(api, head))[^1], "event"));
        var retries = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Submit(api, session, "third", "interrupt", "replace")));
        Assert.All(retries, retry =>
        {
            Assert.True(retry.GetProperty("replayed").GetBoolean());
            Assert.Equal(PathOf(third), PathOf(retry));
            Assert.Equal("interrupted", Field(retry, "delivery"));
            Assert.Equal("queued", Field(retry, "status"));
        });
        await Submit(api, session, "third", "queue", "replace", Conflict);
        await api.SendAsync(HttpMethod.Post, PathOf(head) + "/stop");
        Assert.Equal("running", Field(await api.SendAsync(HttpMethod.Get, PathOf(second)), "status"));
        api.Provider.Release.TrySetResult();
        Assert.Equal("run.completed", Field((await Events(api, second))[^1], "event"));
        Assert.Equal("hello third", Field((await Events(api, third))[^1], "output"));
        Assert.Equal(["hold", "second", "third"], api.Host.Store.Messages(session).Where(r => r.Role == "user").Select(r => r.Content));
        await api.StopAsync();
        await api.StartAsync();
        var replay = await Submit(api, session, "third", "interrupt", "replace");
        Assert.Equal(PathOf(third), PathOf(replay));
        Assert.Equal("completed", Field(replay, "status"));
        Assert.Equal("interrupted", Field(replay, "delivery"));
        Assert.Equal(3, api.Provider.Calls.Count);
    }

    [Fact]
    public async Task KeyedSteeringJoinsOneRunAndDoesNotAlsoIssueItsOwnTurn()
    {
        await using var api = new ApiFixture();
        var head = await Hold(api);
        string session = Session(head);
        var group = await Task.WhenAll(Enumerable.Range(0, 7).Select(_ => Submit(api, session, "amend", "steer", "amend")));
        var child = Assert.Single(group, item => !item.GetProperty("replayed").GetBoolean());
        Assert.All(group, item =>
        {
            Assert.Equal(PathOf(child), PathOf(item));
            Assert.Equal("steered", Field(item, "delivery"));
        });
        await Submit(api, session, "different", "steer", "amend", Conflict);
        await api.SendAsync(HttpMethod.Post, PathOf(child) + "/cancel", expected: Conflict);
        var stop = await api.SendAsync(HttpMethod.Post, PathOf(child) + "/stop");
        Assert.Equal("running", Field(stop, "status"));
        Assert.False(api.Provider.Cancelled.Task.IsCompleted);
        api.Provider.Release.TrySetResult();
        var events = await Events(api, child);
        Assert.Equal(["run.steered", "run.completed"], events.Select(row => Field(row, "event")));
        Assert.Equal("consumed", Field(events[^1], "steer_evidence"));
        var original = await Events(api, head);
        Assert.Single(original, row => Field(row, "event") == "run.steered");
        Assert.Equal("hello amend", Field(original[^1], "output"));
        await api.StopAsync();
        await api.StartAsync();
        var receipt = await Submit(api, session, "amend", "steer", "amend");
        Assert.Equal(PathOf(child), PathOf(receipt));
        Assert.Equal("steered", Field(receipt, "delivery"));
        var state = await api.SendAsync(HttpMethod.Get, PathOf(child));
        Assert.Equal("consumed", Field(state, "steer_evidence"));
        Assert.Equal("completed", Field(state, "status"));
        Assert.Equal(2, api.Provider.Calls.Count);
        Assert.Single(api.Host.Store.Messages(session), row => row.Role == "user" && row.Content == "amend");
    }

    [Fact]
    public async Task UnconsumedCorrectionRetainsItsFifoPlaceWhenTheHeadStops()
    {
        await using var api = new ApiFixture();
        var head = await Hold(api);
        string session = Session(head);
        var first = await Submit(api, session, "first", "queue");
        var child = await Submit(api, session, "amend", "steer", "amend");
        Assert.Equal("steered", Field(child, "delivery"));
        await api.SendAsync(HttpMethod.Post, PathOf(head) + "/stop");
        Assert.Equal("run.completed", Field((await Events(api, first))[^1], "event"));
        var events = await Events(api, child);
        Assert.Equal("run.steered", Field(events[0], "event"));
        Assert.Equal("run.started", Field(events[1], "event"));
        Assert.Equal("hello amend", Field(events[^1], "output"));
        Assert.Equal("steered", Field(await Submit(api, session, "amend", "steer", "amend"), "delivery"));
        Assert.Equal(["hold", "first", "amend"], api.Host.Store.Messages(session).Where(r => r.Role == "user").Select(r => r.Content));
        Assert.Equal(3, api.Provider.Calls.Count);
    }

    [Fact]
    public async Task CancellationAfterCommitNeverResendsGuidanceAndReportsItsDeliveryEvidence()
    {
        await using var api = new ApiFixture();
        var head = await Hold(api);
        string session = Session(head);
        var secondReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Provider.BeforeReply = (text, cancellation) =>
        {
            if (text != "consumed") return Task.CompletedTask;
            secondReady.TrySetResult();
            return Task.Delay(Timeout.Infinite, cancellation);
        };
        var child = await Submit(api, session, "consumed", "steer", "after");
        api.Provider.Release.TrySetResult();
        await secondReady.Task.WaitAsync(Budget, Token);
        await api.SendAsync(HttpMethod.Post, PathOf(head) + "/stop");
        var events = await Events(api, child);
        Assert.Equal("run.cancelled", Field(events[^1], "event"));
        Assert.Equal("needs_confirmation", Field(events[^1], "steer_evidence"));
        await api.StopAsync();
        await api.StartAsync();
        var state = await api.SendAsync(HttpMethod.Get, PathOf(child));
        Assert.Equal("needs_confirmation", Field(state, "steer_evidence"));
        Assert.Equal("cancelled", Field(await Submit(api, session, "consumed", "steer", "after"), "status"));
        Assert.Single(api.Host.Store.Messages(session), row => row.Role == "user" && row.Content == "consumed");
        Assert.Equal(2, api.Provider.Calls.Count);
    }

    [Fact]
    public async Task InvalidPolicyAndUnverifiedHistoryAreRejectedAndExplicitHistoryStaysSeparate()
    {
        await using var api = new ApiFixture();
        var head = await Hold(api);
        string session = Session(head);
        var capabilities = await api.SendAsync(HttpMethod.Get, "/v1/capabilities");
        Assert.True(capabilities.GetProperty("features").GetProperty("run_if_busy").GetBoolean());
        foreach (var policy in new object[] { "finish", "", "STEER", false, 1, new { } })
        {
            var bad = await api.SendAsync(HttpMethod.Post, Runs, new { input = "bad", if_busy = policy }, BadRequest, session: session);
            Assert.Equal("invalid_if_busy", Field(bad.GetProperty("error"), "code"));
        }
        await api.SendAsync(HttpMethod.Post, Runs, new { input = "new", instructions = "override", if_busy = "steer" },
            BadRequest, session: session);
        object History(string text) => new
        {
            input = "follow", if_busy = "steer", conversation_history = new[] { new { role = "user", content = text } }
        };
        await api.SendAsync(HttpMethod.Post, Runs, History("replaced"), Conflict, session: session);
        var child = await api.SendAsync(HttpMethod.Post, Runs, History("hold"), Accepted, session: session);
        Assert.Equal("queued", Field(child, "delivery"));
        api.Provider.Release.TrySetResult();
        Assert.DoesNotContain(await Events(api, head), row => Field(row, "event") == "run.steered");
        Assert.Equal("hello follow", Field((await Events(api, child))[^1], "output"));
        Assert.Equal(2, api.Provider.Calls.Count);
    }

    [Fact]
    public async Task DeclinedGuidanceQueuesAndAnImageKeepsItsOwnInput()
    {
        await using var api = new ApiFixture();
        api.Host.ConfigureTemporary(api.Host.Settings with { Vision = true });
        var head = await Hold(api);
        string session = Session(head);
        var tooLong = new string('a', 262145);
        var waiting = await Submit(api, session, tooLong, "steer", "long");
        Assert.Equal("queued", Field(waiting, "delivery"));
        Assert.Equal(PathOf(waiting), PathOf(await Submit(api, session, tooLong, "steer", "long")));
        await api.SendAsync(HttpMethod.Post, PathOf(waiting) + "/cancel");
        var image = await api.SendAsync(HttpMethod.Post, Runs, new
        {
            session_id = session, if_busy = "steer",
            input = new[] { new { role = "user", content = new object[]
            {
                new { type = "input_text", text = "inspect" },
                new { type = "input_image", image_url = "data:image/png;base64,iVBORw0KGgo=" }
            } } }
        }, Accepted);
        Assert.Equal("queued", Field(image, "delivery"));
        api.Provider.Release.TrySetResult();
        Assert.DoesNotContain(await Events(api, head), row => Field(row, "event") == "run.steered");
        Assert.Equal("hello inspect", Field((await Events(api, image))[^1], "output"));
        Assert.Equal(2, api.Provider.Calls.Count);
        var attachment = Assert.Single(api.Provider.Calls.Last()[^1].Attachments!);
        Assert.Equal("iVBORw0KGgo=", attachment.DataBase64);
    }

    [Fact]
    public async Task FullQueueRejectsBeforeInterruptAndFreesAnAdmissionOnWithdrawal()
    {
        await using var api = new ApiFixture();
        var head = await Hold(api);
        string session = Session(head);
        var children = new List<JsonElement>();
        for (int i = 0; i < TurnService.MaximumPendingPerSession; i++)
            children.Add(await Submit(api, session, "queued " + i, "queue", "key" + i));
        var error = await Submit(api, session, "full", "interrupt", "full", TooManyRequests);
        Assert.Equal("queue_full", Field(error.GetProperty("error"), "code"));
        Assert.Equal(PathOf(children[0]), PathOf(await Submit(api, session, "queued 0", "queue", "key0")));
        var health = await api.SendAsync(HttpMethod.Get, "/health/detailed");
        Assert.Equal(1, health.GetProperty("active_runs").GetInt32());
        Assert.Equal(TurnService.MaximumPendingPerSession, health.GetProperty("queued_runs").GetInt32());
        await api.SendAsync(HttpMethod.Post, PathOf(children[0]) + "/cancel");
        var admitted = await Submit(api, session, "reserved", "queue", "full");
        Assert.Equal("queued", Field(admitted, "delivery"));
        Assert.False(api.Provider.Cancelled.Task.IsCompleted);
        Assert.Single(api.Provider.Calls);
        await api.StopAsync();
        await api.StartAsync();
        var state = await api.SendAsync(HttpMethod.Get, PathOf(admitted));
        Assert.Equal("failed", Field(state, "status"));
        Assert.Equal("not_dispatched", Field(state, "reason"));
        Assert.Equal(PathOf(admitted), PathOf(await Submit(api, session, "reserved", "queue", "full")));
        Assert.Single(api.Provider.Calls);
    }

    [Theory]
    [InlineData("foreground")]
    [InlineData("job")]
    [InlineData("websocket")]
    [InlineData("hook")]
    public async Task BusyHintsDoNotControlOtherOwners(string owner)
    {
        await using var hook = new WebhookFixture();
        var api = hook.Api;
        api.Provider.PauseWhen = _ => true;
        await hook.StartAsync();
        await using var client = new GatewayClient();
        await client.ConnectNativeAsync(api.Client.BaseAddress!, Key, Token);
        Task? running = null;
        switch (owner)
        {
            case "foreground":
                var existing = await api.NewSessionAsync();
                running = api.SendAsync(HttpMethod.Post, $"/api/sessions/{existing}/chat", new { input = "hold", stream = false });
                break;
            case "job":
                var job = await api.SendAsync(HttpMethod.Post, "/api/jobs", new { name = "test", prompt = "hold", schedule = "every 2h" });
                running = api.SendAsync(HttpMethod.Post, "/api/jobs/" + Field(job.GetProperty("job"), "id") + "/run");
                break;
            case "websocket":
                var chat = await client.CreateAsync(cancellationToken: Token);
                await client.SubmitAsync(chat.Id, "hold", cancellationToken: Token);
                break;
            case "hook":
                await hook.SendAsync(Accepted);
                break;
        }
        try
        {
            await api.Provider.Paused.Task.WaitAsync(Budget, Token);
            string session = Assert.Single(api.Host.Store.List()).Id;
            foreach (var policy in new[] { "queue", "steer", "interrupt" })
                await Submit(api, session, "rejected", policy, "retry", Conflict);
            Assert.False(api.Provider.Cancelled.Task.IsCompleted);
            Assert.Single(api.Provider.Calls);
        }
        finally
        {
            api.Provider.Release.TrySetResult();
            if (running != null) await running.WaitAsync(Budget, Token);
        }
    }

    [Theory]
    [InlineData("queued", "queue", "queued", "not_dispatched")]
    [InlineData("steering", "steer", "steered", "delivery_uncertain")]
    [InlineData("in_progress", "interrupt", "interrupted", "execution_uncertain")]
    public async Task AbruptRestartRetainsAdmissionAndReportsTheLastDurableBoundary(
        string status, string policy, string delivery, string reason)
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        var session = await api.NewSessionAsync();
        await api.StopAsync();
        const string key = "uncertain-retry", message = "an input kept only in the live queue";
        const string run = "run_process_loss";
        string retry = ApiInput.Hash($"Run\n{session}\n{key}");
        var original = new TurnInput(TurnKind.Run, session, null, null, null, [], new("user", message), false, true, retry, policy);
        using (var ledger = new TurnLedger(api.Host.Profile.Home))
            ledger.Admit(new TurnState(run, TurnKind.Run, session, HermesApi.Model, DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                status, Delivery: delivery, WasQueued: true, Promoted: status == "in_progress"), retry, original.Fingerprint());
        await api.StartAsync();
        var receipt = await Submit(api, session, message, policy, key);
        Assert.True(receipt.GetProperty("replayed").GetBoolean());
        Assert.Equal(run, Field(receipt, "run_id"));
        Assert.Equal(delivery, Field(receipt, "delivery"));
        Assert.Equal("failed", Field(receipt, "status"));
        var recovered = await api.SendAsync(HttpMethod.Get, PathOf(receipt));
        Assert.Equal(reason, Field(recovered, "reason"));
        if (status == "steering") Assert.Equal("unknown", Field(recovered, "steer_evidence"));
        var stream = await Events(api, receipt);
        Assert.Equal(status == "in_progress", stream.Any(row => Field(row, "event") == "run.started"));
        Assert.Equal(reason, Field(stream[^1], "reason"));
        Assert.Equal("run.failed", Field(stream[^1], "event"));
        await Submit(api, session, message + " changed", policy, key, Conflict);
        Assert.Empty(api.Provider.Calls);
        Assert.Empty(api.Host.Store.Messages(session));
    }

    [Fact]
    public async Task ConversationAliasesCanOnlyAffectTheirOwnRun()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        var head = await api.SendAsync(HttpMethod.Post, Runs, new { input = "hold", conversation = "busy" }, Accepted);
        await api.Provider.Paused.Task.WaitAsync(Budget, Token);
        var busy = await api.SendAsync(HttpMethod.Post, Runs,
            new { input = "queued", conversation = new { id = "busy" }, if_busy = "queue" }, Accepted);
        Assert.Equal("queued", Field(busy, "delivery"));
        Assert.Equal(Session(head), Session(busy));
        var separate = await api.SendAsync(HttpMethod.Post, Runs,
            new { input = "parallel", conversation = "other", if_busy = "interrupt" }, Accepted);
        Assert.Equal("started", Field(separate, "delivery"));
        Assert.NotEqual(Session(head), Session(separate));
        Assert.Equal("hello parallel", Field((await Events(api, separate))[^1], "output"));
        Assert.False(api.Provider.Cancelled.Task.IsCompleted);
        var privateId = api.Host.Store.Create("private").Id;
        await Submit(api, privateId, "secret", "interrupt", expected: NotFound);
        await api.SendAsync(HttpMethod.Post, Runs,
            new { input = "bad", conversation = "other", if_busy = "interrupt" }, BadRequest, session: Session(head));
        api.Provider.Release.TrySetResult();
        Assert.Equal("hello queued", Field((await Events(api, busy))[^1], "output"));
        Assert.Equal(3, api.Provider.Calls.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QueuedInputCannotBeRedirectedWhenTheEmbeddingHostChangesModel(bool changeModel)
    {
        await using var api = new ApiFixture();
        var head = await Hold(api);
        string session = Session(head);
        var queued = await Submit(api, session, "queued", "queue", "model");
        if (changeModel)
        {
            api.Host.ConfigureTemporary(api.Host.Settings with { Model = "other" });
            await Submit(api, session, "replacement", "interrupt", expected: Conflict);
            Assert.False(api.Provider.Cancelled.Task.IsCompleted);
        }
        else api.Host.RememberSession(session);
        api.Provider.Release.TrySetResult();
        var events = await Events(api, queued);
        if (changeModel)
        {
            Assert.Equal("run.failed", Field(events[^1], "event"));
            Assert.Equal("not_dispatched", Field(events[^1], "reason"));
            Assert.Equal("failed", Field(await Submit(api, session, "queued", "queue", "model"), "status"));
            Assert.Single(api.Provider.Calls);
        }
        else
        {
            Assert.Equal("hello queued", Field(events[^1], "output"));
            Assert.Equal(2, api.Provider.Calls.Count);
        }
        Assert.All(api.Models, model => Assert.Equal("fixture", model));
    }
}
