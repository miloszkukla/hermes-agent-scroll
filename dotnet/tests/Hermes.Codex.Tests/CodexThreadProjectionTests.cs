using Hermes.Core;

namespace Hermes.Codex.Tests;

public sealed partial class CodexThreadTests
{
    private static void Usage(Wire w, object last) => w.Push("thread/tokenUsage/updated", new
    {
        threadId = ThreadId, turnId = w.Current,
        tokenUsage = new { last, total = new { inputTokens = 1354, outputTokens = 98 }, modelContextWindow = 128000 }
    });

    private static object Echo(string text = Question, string id = "user") => new
    {
        type = "userMessage", id,
        content = new[] { new { type = "text", text, text_elements = Array.Empty<object>() } }
    };

    [Fact]
    public async Task BeforeAcknowledgmentEventsAreBoundToTheAcceptedTurnAndPublishOnlyTheCanonicalAnswer()
    {
        var submit = new TaskCompletionSource<System.Text.Json.JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var wire = new Wire
        {
            OnThread = w => w.Push("thread/started", new { thread = w.Confirmation["thread"] }),
            OnSubmit = _ => submit.Task,
            OnTurn = w =>
            {
                w.Push("warning", new { threadId = ThreadId, message = Hidden });
                w.Push("thread/status/changed", new { threadId = ThreadId, status = new { type = "active", activeFlags = Array.Empty<object>() } });
                w.Push("turn/started", new { threadId = ThreadId, turn = w.Running() });
                w.Item(Echo(), start: true);
                w.Item(Echo());
                w.Item(new { type = "reasoning", id = "r" }, start: true);
                w.Push("item/reasoning/summaryPartAdded", new { threadId = ThreadId, turnId = TurnId, itemId = "r", summaryIndex = 0 });
                w.Push("item/reasoning/summaryTextDelta", new { threadId = ThreadId, turnId = TurnId, itemId = "r", summaryIndex = 0, delta = Hidden });
                w.Push("item/reasoning/textDelta", new { threadId = ThreadId, turnId = TurnId, itemId = "r", contentIndex = 0, delta = Hidden });
                w.Item(new { type = "reasoning", id = "r", content = new[] { Hidden } });
                w.Item(Answer(Hidden, "notice", "commentary"));
                w.Item(Answer(Hidden, "part", "partial_answer"));
                Usage(w, new { inputTokens = 10, outputTokens = 1, cachedInputTokens = 0 });
                w.Item(Answer(""), start: true);
                w.Delta("answer", Hidden);
                w.Delta("answer", Hidden);
                w.Item(Answer());
                Usage(w, new
                {
                    inputTokens = 34, outputTokens = 6, cachedInputTokens = 3, totalTokens = 40,
                    cacheWriteInputTokens = 0, reasoningOutputTokens = 1
                });
                w.Push("account/rateLimits/updated", new { rateLimits = new { } });
                w.Push("account/updated", new { authMode = "chatgpt", reason = "workspaceRoutingReady" });
                w.Push("thread/status/changed", new { threadId = ThreadId, status = new { type = "idle" } });
                w.Done(Answer());
            }
        };
        var thread = await CodexThread.StartAsync(wire, Model, Token);
        var shown = new List<string>();
        var sending = thread.SendAsync(Question, shown.Add, Token);
        Assert.False(sending.IsCompleted);
        Assert.Empty(shown);
        Assert.NotEmpty(wire.Notices);
        submit.SetResult(Json(new { turn = wire.Running() }));
        var reply = await sending.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal("Reply", Assert.Single(shown));
        Assert.Equal("Reply", reply.Text);
        Assert.Equal(new TokenUsage(34, 6, 3), reply.Usage);
        Assert.Empty(wire.Notices);
    }

    private static async Task RejectTurn(Action<Wire> events, bool appendValid = true)
    {
        var wire = new Wire
        {
            OnTurn = w =>
            {
                events(w);
                if (appendValid) w.Success();
            }
        };
        var thread = await CodexThread.StartAsync(wire, Model, Token);
        var shown = new List<string>();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => thread.SendAsync(Question, shown.Add, Token));
        Assert.Null(error.InnerException);
        Assert.DoesNotContain(Hidden, error.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => thread.SendAsync("new turn", shown.Add, Token));
        Assert.Empty(shown);
        Assert.Equal(["thread/start", "turn/start"], wire.Calls.Select(call => call.Method));
    }

    [Theory]
    [InlineData("commandExecution")]
    [InlineData("functionCallOutput")]
    [InlineData("fileChange")]
    [InlineData("mcpToolCall")]
    [InlineData("dynamicToolCall")]
    [InlineData("collabAgentToolCall")]
    [InlineData("subAgentActivity")]
    [InlineData("webSearch")]
    [InlineData("imageView")]
    [InlineData("imageGeneration")]
    [InlineData("enteredReviewMode")]
    [InlineData("contextCompaction")]
    [InlineData("hookPrompt")]
    [InlineData("plan")]
    [InlineData("sleep")]
    [InlineData("unrecognized")]
    public async Task NoUnexpectedItemCanAppearInTheTurnOrItsSummary(string type)
    {
        object item = new { type, id = "tool", text = Hidden };
        await RejectTurn(w => w.Item(item, start: true));
        await RejectTurn(w => w.Item(item));
        await RejectTurn(w => { w.Item(Answer()); w.Done(Answer(), item); }, appendValid: false);
    }

    [Theory]
    [InlineData("error")]
    [InlineData("model/rerouted")]
    [InlineData("turn/plan/updated")]
    [InlineData("turn/diff/updated")]
    [InlineData("modelProvider/authRecoveryStarted")]
    [InlineData("hook/started")]
    [InlineData("thread/compacted")]
    [InlineData("thread/environment/connected")]
    [InlineData("thread/settings/updated")]
    [InlineData("thread/closed")]
    [InlineData("item/commandExecution/outputDelta")]
    [InlineData("item/fileChange/patchUpdated")]
    [InlineData("item/mcpToolCall/progress")]
    [InlineData("item/autoApprovalReview/started")]
    [InlineData("serverRequest/resolved")]
    [InlineData("account/login/completed")]
    [InlineData("account/gatewayOAuth/changed")]
    [InlineData("unexpected")]
    public Task UnknownOrIncompatibleActivityStopsTheTurn(string method) => RejectTurn(w =>
        w.Push(method, new { threadId = ThreadId, turnId = TurnId, willRetry = true, message = Hidden }));

    [Fact]
    public async Task WrongAuthorityOrMissingIdentifiersFailClosed()
    {
        await RejectTurn(w => w.Push("turn/started", new { threadId = "elsewhere", turn = w.Running() }));
        await RejectTurn(w => w.Push("item/completed", new { threadId = ThreadId, turnId = "old", item = Answer(Hidden) }));
        await RejectTurn(w => w.Push("item/started", new { turnId = TurnId, item = Answer(Hidden) }));
        await RejectTurn(w => w.Push("item/agentMessage/delta", new { threadId = ThreadId, turnId = TurnId, delta = Hidden }));
        await RejectTurn(w => w.Push("thread/tokenUsage/updated", new { threadId = ThreadId, turnId = "old" }));
        await RejectTurn(w => w.Push("thread/status/changed", new { threadId = ThreadId, status = new { type = "active", activeFlags = new[] { "waitingOnApproval" } } }));
        await RejectTurn(w => w.Push("account/updated", new { authMode = "apiKey" }));
        await RejectTurn(w => w.Push("account/updated", new { authMode = "chatgpt", reason = "unknown" }));
        await RejectTurn(w => w.Push("remoteControl/status/changed", new { status = "connected" }));
        await RejectTurn(w => w.Push("warning", new { threadId = "wrong", message = Hidden }));
    }

    [Fact]
    public async Task MixedInputUnexpectedContentAndUnresolvedItemsAreNeverShown()
    {
        await RejectTurn(w => w.Item(Echo(Hidden)));
        await RejectTurn(w => { w.Item(Echo()); w.Item(Echo(id: "unexpected")); });
        await RejectTurn(w => w.Item(new { type = "userMessage", id = "user", content = new[] { new { type = "image", url = Hidden } } }));
        await RejectTurn(w => w.Item(new { type = "userMessage", id = "user", content = new[] { new { type = "text", text = Question, text_elements = new[] { Hidden } } } }));
        await RejectTurn(w => { w.Item(Answer("", "r"), start: true); w.Item(new { type = "reasoning", id = "r" }); });
        await RejectTurn(w => w.Delta("dangling", Hidden));
        await RejectTurn(w => w.Item(Answer(Hidden, id: "another")));
        await RejectTurn(w => w.Item(Answer(Hidden, phase: "invalid")));
    }

    [Theory]
    [InlineData("toolCalls")]
    [InlineData("functionCall")]
    [InlineData("delivery")]
    [InlineData("fileEnvironment")]
    [InlineData("memoryCitation")]
    [InlineData("questions")]
    [InlineData("moderation")]
    public Task AssistantLabelsCannotHideAdditionalActionsOrPrivateFields(string field)
    {
        var item = new Dictionary<string, object>
        {
            ["type"] = "agentMessage", ["id"] = "answer", ["text"] = Hidden, ["phase"] = "final_answer",
            [field] = field switch
            {
                "delivery" => "async",
                "moderation" => new { moderated = true },
                _ => new[] { new { action = Hidden } }
            }
        };
        return RejectTurn(w => { w.Item(item); w.Done(); }, false);
    }

    [Fact]
    public async Task PrivateReasoningContainersCannotCarryExtraActions()
    {
        await RejectTurn(w => w.Item(new { type = "reasoning", id = "r", content = new[] { new { type = "commandExecution" } } }));
        await RejectTurn(w => w.Item(new { type = "reasoning", id = "r", tools = new[] { Hidden } }));
    }

    [Fact]
    public async Task AmbiguousOrInterruptedCompletionNeverReleasesBufferedText()
    {
        await RejectTurn(w => { w.Delta("answer", Hidden); w.Done(); }, false);
        await RejectTurn(w => { w.Item(Answer(Hidden)); w.Done(Answer("conflict")); }, false);
        await RejectTurn(w => { w.Item(Answer(Hidden)); w.Done(Answer(Hidden, "different")); }, false);
        await RejectTurn(w => { w.Item(Answer()); w.Done(Answer(), Answer()); }, false);
        await RejectTurn(w => { w.Item(Answer()); w.Done(); w.Done(); }, false);
        await RejectTurn(w => { w.Item(Answer()); w.Done(); w.Item(Answer(Hidden)); }, false);
        await RejectTurn(w => { w.Item(Answer(Hidden)); w.Item(Answer(Hidden)); w.Done(); }, false);
        await RejectTurn(w => { w.Item(Answer(Hidden, phase: "commentary")); w.Done(); }, false);
        await RejectTurn(w => { w.Item(Answer(Hidden)); }, false);
        await RejectTurn(w => { w.Done(Answer()); }, false);
        await RejectTurn(w => { w.Item(Answer("<turn_aborted/>")); w.Done(); }, false);
        await RejectTurn(w => { w.Item(Answer()); w.Push("turn/completed", new { threadId = ThreadId, turn = new { id = "wrong", status = "completed", items = Array.Empty<object>() } }); }, false);
        foreach (string status in new[] { "failed", "interrupted", "inProgress", "completed" })
            await RejectTurn(w =>
            {
                w.Item(Answer(Hidden));
                w.Push("turn/completed", new { threadId = ThreadId, turn = new { id = TurnId, status, error = new { message = Hidden }, items = Array.Empty<object>() } });
            }, false);
    }

    [Fact]
    public async Task InvalidUsageIsNeitherEstimatedNorAttachedToAReply()
    {
        await RejectTurn(w => Usage(w, new { inputTokens = 10, cachedInputTokens = 11, outputTokens = 0 }));
        await RejectTurn(w => Usage(w, new { inputTokens = 10, cachedInputTokens = 0, outputTokens = -1 }));
        await RejectTurn(w => Usage(w, new { inputTokens = long.MaxValue, cachedInputTokens = 0, outputTokens = 1 }));
        await RejectTurn(w => Usage(w, new { inputTokens = 10, cachedInputTokens = 0, outputTokens = 10, totalTokens = 0 }));
        await RejectTurn(w => Usage(w, new { inputTokens = 10, cachedInputTokens = 0, outputTokens = 10, reasoningOutputTokens = 11 }));
    }
}
