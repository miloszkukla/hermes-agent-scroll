using System.Text.Json;
using System.Threading.Channels;
using Hermes.Codex;
using Hermes.Core;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private string TestCodexPath => Path.Join(_root.FullName, "trusted-test-binary");

    private static Task<bool> AcceptCodex(ApprovalRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Assert.Equal("codex_start", request.ToolName);
        return Task.FromResult(true);
    }

    private AgentHost CodexHost(FakeCodex link) => new(_profile, options =>
    {
        _routes.Enqueue(options);
        return _provider;
    })
    {
        OpenCodex = async (home, executable, op, model, approval, token) =>
        {
            Assert.Equal(_profile.Home, home);
            Assert.Equal(TestCodexPath, executable);
            Assert.Equal(op == CodexOperation.Chat, model != null);
            link.Reviews++;
            if (!await approval(new ApprovalRequest("codex_start", "Start Codex?", $"{op} · {model}"), token)) return null;
            link.Launches++;
            return link;
        }
    };

    private async Task<ICodexChat> OpenCodexChat(AgentHost host)
    {
        var chat = await host.StartCodexAsync(TestCodexPath, "demo-model", AcceptCodex, Token);
        Assert.NotNull(chat);
        return chat;
    }

    private sealed class FakeCodex : ICodexLink
    {
        private const string Thread = "test-thread";
        private const string Login = "00000000-0000-4000-8000-000000000221";
        private readonly Channel<CodexNotice> _events = Channel.CreateUnbounded<CodexNotice>();
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Submitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly List<string> Calls = [];
        internal readonly List<string> Prompts = [];
        internal string? User = "synthetic-user";
        internal string Account = "private-workspace";
        internal string Answer = "Verified answer";
        internal int Reviews;
        internal int Launches;
        internal int Disposals;
        internal bool Isolated = true;
        internal bool Lost;
        internal bool Delay;
        internal bool OmitUsage;
        internal bool UnconfirmedUsage;
        internal bool Crash;
        internal Action? OnThread;
        internal Action? OnTurn;
        public Task Completion => _exited.Task;

        public void Check()
        {
            if (Lost || Completion.IsCompleted) throw new IOException("Selected state changed.");
        }

        public ValueTask DisposeAsync()
        {
            Disposals++;
            Exit();
            return ValueTask.CompletedTask;
        }

        internal void Exit()
        {
            _exited.TrySetResult();
            _events.Writer.TryComplete();
        }

        public bool TryRead(out CodexNotice? notice) => _events.Reader.TryRead(out notice);
        public Task<CodexNotice> ReadAsync(CancellationToken token) => _events.Reader.ReadAsync(token).AsTask();

        public Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Check();
            Calls.Add(method);
            var args = JsonSerializer.SerializeToElement(parameters, JsonSerializerOptions.Web);
            static Task<JsonElement> Result(object data) => Task.FromResult(JsonSerializer.SerializeToElement(data));
            void Notice(string topic, object data) => _events.Writer.TryWrite(new(topic, JsonSerializer.SerializeToElement(data)));
            switch (method)
            {
                case "account/read":
                    return User == null
                        ? Result(new { requiresOpenaiAuth = true, account = (object?)null })
                        : Result(new
                        {
                            requiresOpenaiAuth = true, account = new { type = "chatgpt", email = "example@example.invalid" },
                            userId = User, workspaceRouting = new { chatgptAccountId = Account }
                        });
                case "account/login/start":
                    Assert.Equal("chatgptDeviceCode", args.GetProperty("type").GetString());
                    User = "signed-in";
                    Notice("account/login/completed", new { loginId = Login, success = true, error = (string?)null });
                    return Result(new
                    {
                        type = "chatgptDeviceCode", loginId = Login, userCode = "ABCD-1234",
                        verificationUrl = "https://auth.openai.com/codex/device"
                    });
                case "account/logout":
                    User = null;
                    return Result(new { });
                case "thread/start":
                    OnThread?.Invoke();
                    return Result(new
                    {
                        isolatedDynamicTools = Isolated, model = "demo-model", modelProvider = "openai", cwd = "/work",
                        sandbox = new { type = "readOnly", networkAccess = false }, approvalPolicy = "never", approvalsReviewer = "user",
                        thread = new
                        {
                            id = Thread, ephemeral = true, cwd = "/work", environments = Array.Empty<object>(),
                            model = "demo-model", modelProvider = "openai", status = new { type = "idle" }, turns = Array.Empty<object>()
                        },
                        instructionSources = Array.Empty<string>(), runtimeWorkspaceRoots = Array.Empty<string>()
                    });
                case "turn/start":
                    Assert.Equal(Thread, args.GetProperty("threadId").GetString());
                    var input = Assert.Single(args.GetProperty("input").EnumerateArray());
                    Prompts.Add(input.GetProperty("text").GetString()!);
                    var id = "turn-" + Prompts.Count;
                    OnTurn?.Invoke();
                    Submitted.TrySetResult();
                    if (Crash) throw new IOException("Simulated wire failure before acknowledgment.");
                    if (!Delay)
                    {
                        var item = new { type = "agentMessage", id = "answer-" + id, phase = "final_answer", text = Answer };
                        Notice("item/completed", new { threadId = Thread, turnId = id, item });
                        var usage = new { inputTokens = 11, cachedInputTokens = 3, outputTokens = 6, reasoningOutputTokens = 0, totalTokens = 17 };
                        if (!OmitUsage)
                            Notice("thread/tokenUsage/updated", new { threadId = Thread, turnId = id, tokenUsage = new { last = usage, total = usage } });
                        if (UnconfirmedUsage) Notice("turn/completed", new { threadId = Thread, turn = new { id, status = "failed" } });
                        Notice("turn/completed", new { threadId = Thread, turn = new { id, status = "completed", items = new[] { item } } });
                    }
                    return Result(new { turn = new { id, items = Array.Empty<object>(), status = "inProgress" } });
                case "turn/interrupt":
                case "account/login/cancel":
                    return Result(new { });
                default: throw new InvalidOperationException("Unexpected Codex method.");
            }
        }
    }
}
