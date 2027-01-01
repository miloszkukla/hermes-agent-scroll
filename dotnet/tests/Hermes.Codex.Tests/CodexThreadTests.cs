using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hermes.Codex.Tests;

public sealed partial class CodexThreadTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Model = "stub-model";
    private const string ThreadId = "thread-1";
    private const string TurnId = "turn-1";
    private const string Hidden = "synthetic-private-diagnostic";
    private const string Question = "What does this mean?\n原文";

    internal static JsonObject Confirmed() => JsonNode.Parse("""
        {
          "isolatedDynamicTools":true,
          "model":"stub-model","modelProvider":"openai","cwd":"/work","approvalPolicy":"never","approvalsReviewer":"user",
          "runtimeWorkspaceRoots":[],"instructionSources":[],"disabledPluginIds":[],"serviceTier":null,
          "activePermissionProfile":null,"multiAgentMode":"explicitRequestOnly",
          "sandbox":{"type":"readOnly","networkAccess":false},
          "thread":{
            "id":"thread-1","sessionId":"thread-1","ephemeral":true,"path":null,"environments":[],
            "cwd":"/work","turns":[],"model":"stub-model","modelProvider":"openai","preview":"",
            "parentThreadId":null,"source":"vscode","status":{"type":"idle"},"cliVersion":"0.180.0"
          }
        }
        """)!.AsObject();

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web);

    private sealed class Wire : ICodexWire
    {
        internal readonly JsonObject Confirmation = Confirmed();
        internal readonly List<(string Method, JsonElement Parameters)> Calls = [];
        internal readonly Queue<CodexNotice> Notices = [];
        internal Action<Wire>? OnThread { get; set; }
        internal Action<Wire>? OnTurn { get; set; }
        internal Func<CancellationToken, Task<JsonElement>>? OnInterrupt { get; set; }
        internal Func<CancellationToken, Task<CodexNotice>>? OnRead { get; set; }
        internal Func<CancellationToken, Task<JsonElement>>? OnSubmit { get; set; }
        internal string Current = TurnId;

        internal void Push(string method, object parameters) => Notices.Enqueue(new(method, Json(parameters)));

        internal object Running() => new
        {
            id = Current, rootTurnId = Current, items = Array.Empty<object>(), itemsView = "notLoaded", status = "inProgress"
        };

        internal void Item(object item, bool start = false) =>
            Push(start ? "item/started" : "item/completed", new { threadId = ThreadId, turnId = Current, item });

        internal void Delta(string itemId, string text) =>
            Push("item/agentMessage/delta", new { threadId = ThreadId, turnId = Current, itemId, delta = text });

        internal void Done(params object[] items) =>
            Push("turn/completed", new { threadId = ThreadId, turn = new { id = Current, items, itemsView = "summary", status = "completed" } });

        internal void Success()
        {
            Item(Answer());
            Done(Answer());
        }

        public Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Calls.Add((method, Json(parameters)));
            switch (method)
            {
                case "thread/start":
                    OnThread?.Invoke(this);
                    return Task.FromResult(Json(Confirmation));
                case "turn/start":
                    OnTurn?.Invoke(this);
                    return OnSubmit?.Invoke(token) ?? Task.FromResult(Json(new { turn = Running() }));
                case "turn/interrupt":
                    return OnInterrupt?.Invoke(token) ?? Task.FromResult(Json(new { }));
                default:
                    throw new InvalidOperationException(Hidden);
            }
        }

        public bool TryRead(out CodexNotice? notice) => Notices.TryDequeue(out notice);

        public Task<CodexNotice> ReadAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (Notices.TryDequeue(out var notice)) return Task.FromResult(notice);
            return OnRead?.Invoke(token) ?? throw new IOException(Hidden);
        }
    }

    private static object Answer(string text = "Reply", string id = "answer", string? phase = "final_answer") =>
        new { type = "agentMessage", id, text, phase };

    [Fact]
    public async Task StartsFreshEphemeralThreadAndOnlySubmitsNewTextWithEnvironmentAccessDisabledEveryTime()
    {
        var wire = new Wire { OnTurn = w => w.Success() };
        wire.Push("configWarning", new { summary = Hidden });
        wire.Push("remoteControl/status/changed", new { status = "disabled" });
        var thread = await CodexThread.StartAsync(wire, Model, Token);
        var expected = Json(new
        {
            model = Model, modelProvider = "openai", cwd = "/work", sandbox = "read-only", approvalPolicy = "never",
            ephemeral = true, allowProviderModelFallback = false, isolatedDynamicTools = true,
            environments = Array.Empty<object>(), dynamicTools = Array.Empty<object>(),
            baseInstructions = "You are a text assistant.",
            developerInstructions = "Respond in plain text. No tools are available."
        });
        Assert.True(JsonElement.DeepEquals(expected, Assert.Single(wire.Calls).Parameters));
        foreach (var text in new[] { Question, "Only the new prompt" })
        {
            wire.Current = "turn-" + wire.Calls.Count;
            var shown = new List<string>();
            var reply = await thread.SendAsync(text, shown.Add, Token);
            Assert.Equal("Reply", Assert.Single(shown));
            Assert.Equal("Reply", reply.Text);
            Assert.Null(reply.Usage);
            var prompt = Json(new
            {
                threadId = ThreadId, environments = Array.Empty<object>(),
                input = new[] { new { type = "text", text, text_elements = Array.Empty<object>() } }
            });
            Assert.True(JsonElement.DeepEquals(prompt, wire.Calls[^1].Parameters));
        }
        Assert.Equal(["thread/start", "turn/start", "turn/start"], wire.Calls.Select(call => call.Method));
    }

    [Theory]
    [InlineData("isolatedDynamicTools")]
    [InlineData("runtimeWorkspaceRoots")]
    [InlineData("instructionSources")]
    [InlineData("approvalPolicy")]
    [InlineData("approvalsReviewer")]
    [InlineData("cwd")]
    [InlineData("model")]
    [InlineData("modelProvider")]
    [InlineData("sandbox")]
    [InlineData("sandbox.networkAccess")]
    [InlineData("sandbox.type")]
    [InlineData("thread")]
    [InlineData("thread.id")]
    [InlineData("thread.environments")]
    [InlineData("thread.ephemeral")]
    [InlineData("thread.status")]
    [InlineData("thread.model")]
    [InlineData("thread.modelProvider")]
    [InlineData("thread.cwd")]
    [InlineData("thread.turns")]
    public Task MissingIsolationConfirmationNeverStartsAChat(string property) => RejectPolicy(property, null);

    [Theory]
    [InlineData("isolatedDynamicTools", "false")]
    [InlineData("isolatedDynamicTools", "\"true\"")]
    [InlineData("runtimeWorkspaceRoots", "[\"/work\"]")]
    [InlineData("instructionSources", "[\"/work/AGENTS.md\"]")]
    [InlineData("approvalPolicy", "\"on-request\"")]
    [InlineData("approvalsReviewer", "\"auto_review\"")]
    [InlineData("activePermissionProfile", "{\"id\":\"unsafe\"}")]
    [InlineData("multiAgentMode", "\"proactive\"")]
    [InlineData("modelProvider", "\"alternate\"")]
    [InlineData("model", "\"other-model\"")]
    [InlineData("cwd", "\"/data\"")]
    [InlineData("sandbox.type", "\"workspaceWrite\"")]
    [InlineData("sandbox.networkAccess", "true")]
    [InlineData("sandbox.writableRoots", "[\"/\"]")]
    [InlineData("thread.environments", "null")]
    [InlineData("thread.environments", "[{}]")]
    [InlineData("thread.path", "\"saved\"")]
    [InlineData("thread.turns", "[{}]")]
    [InlineData("thread.ephemeral", "false")]
    [InlineData("thread.parentThreadId", "\"parent\"")]
    [InlineData("thread.forkedFromId", "\"parent\"")]
    [InlineData("thread.sessionId", "\"different\"")]
    [InlineData("thread.status", "{\"type\":\"active\"}")]
    [InlineData("thread.cwd", "\"/home\"")]
    [InlineData("thread.model", "\"other\"")]
    [InlineData("thread.modelProvider", "\"other\"")]
    [InlineData("thread.preview", "\"old prompt\"")]
    [InlineData("thread.instructionSources", "[\"secret\"]")]
    [InlineData("dynamicTools", "[{}]")]
    [InlineData("allowProviderModelFallback", "true")]
    [InlineData("developerInstructions", "\"unreviewed\"")]
    public Task IncompatibleThreadOrAuthorityIsRejected(string property, string json) => RejectPolicy(property, json);

    private static async Task RejectPolicy(string property, string? json)
    {
        var wire = new Wire();
        var parts = property.Split('.');
        var root = parts.Length == 1 ? wire.Confirmation : wire.Confirmation[parts[0]]!.AsObject();
        if (json == null) Assert.True(root.Remove(parts[^1]));
        else root[parts[^1]] = JsonNode.Parse(json);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => CodexThread.StartAsync(wire, Model, Token));
        Assert.Null(ex.InnerException);
        Assert.Equal("thread/start", Assert.Single(wire.Calls).Method);
    }

    [Theory]
    [InlineData("")]
    [InlineData("-.raw")]
    [InlineData("file:///data/model")]
    [InlineData("unknown\nsuffix")]
    public async Task BadModelNeverReachesTheWire(string model)
    {
        var wire = new Wire();
        await Assert.ThrowsAsync<ArgumentException>(() => CodexThread.StartAsync(wire, model, Token));
        Assert.Empty(wire.Calls);
    }
}
