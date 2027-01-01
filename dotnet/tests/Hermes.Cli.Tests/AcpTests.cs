using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Hermes.Core;

namespace Hermes.Cli.Tests;

public sealed class AcpTests
{
    private sealed class LinesIn : TextReader
    {
        internal readonly Channel<string> Lines = Channel.CreateUnbounded<string>();
        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
            await Lines.Reader.WaitToReadAsync(cancellationToken) ? await Lines.Reader.ReadAsync(cancellationToken) : null;
    }

    private sealed class LinesOut : TextWriter
    {
        internal readonly Channel<JsonElement> Lines = Channel.CreateUnbounded<JsonElement>();
        public override Encoding Encoding => Encoding.UTF8;
        public override void WriteLine(string? value) => Lines.Writer.TryWrite(JsonSerializer.Deserialize<JsonElement>(value!));
    }

    private sealed class Editor : IAsyncDisposable
    {
        private readonly LinesIn _in = new();
        private readonly LinesOut _out = new();
        private readonly CancellationTokenSource _timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        private readonly Task<int> _server;
        internal readonly List<JsonElement> Seen = [];

        internal Editor(CliFixture fixture)
        {
            _timeout.CancelAfter(TimeSpan.FromSeconds(30));
            _server = fixture.App(_in, _out, TextWriter.Null).RunAsync(
                ["--home", fixture.Root, "acp", "--workspace", fixture.Workspace], _timeout.Token);
        }

        internal void Send(object message) => _in.Lines.Writer.TryWrite(JsonSerializer.Serialize(message, CliApplication.Json));
        internal void Request(int? id, string method, object args) => Send(new { jsonrpc = "2.0", id, method, @params = args });

        internal async Task<JsonElement> Until(Func<JsonElement, bool> desired)
        {
            while (true)
            {
                var value = await _out.Lines.Reader.ReadAsync(_timeout.Token);
                Seen.Add(value);
                if (desired(value))
                    return value;
            }
        }

        internal Task<JsonElement> Reply(int id) => Until(x =>
            x.TryGetProperty("id", out var value) && value.ValueKind == JsonValueKind.Number && value.GetInt32() == id);

        internal async Task<string> Start(string cwd)
        {
            Request(1, "initialize", new { protocolVersion = 1, clientCapabilities = new { } });
            var init = (await Reply(1)).GetProperty("result");
            Assert.Equal(1, init.GetProperty("protocolVersion").GetInt32());
            Assert.True(init.GetProperty("agentCapabilities").GetProperty("loadSession").GetBoolean());
            Request(2, "session/new", new { cwd, mcpServers = Array.Empty<object>() });
            return (await Reply(2)).GetProperty("result").GetProperty("sessionId").GetString()!;
        }

        public async ValueTask DisposeAsync()
        {
            _in.Lines.Writer.TryComplete();
            await _server.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            _timeout.Dispose();
            _in.Dispose();
            _out.Dispose();
        }
    }

    [Fact]
    public async Task EditorCannotSetPrivateSpeedOrSendAQueuedSpeedControl()
    {
        using var f = new CliFixture();
        await using var editor = new Editor(f);
        string sessionId = await editor.Start(f.Workspace);
        int id = 2;
        foreach (var text in new[] { "/fast auto", "/q add /fast fast" })
        {
            editor.Request(++id, "session/prompt", new
            {
                sessionId, prompt = new[] { new { type = "text", text } }
            });
            var error = (await editor.Reply(id)).GetProperty("error");
            Assert.Equal(-32602, error.GetProperty("code").GetInt32());
            Assert.Contains("Type /fast", error.GetProperty("message").GetString());
        }
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task EditorCannotSendPrivateLiveCommandsOrInvitations()
    {
        using var f = new CliFixture();
        await using var editor = new Editor(f);
        string sessionId = await editor.Start(f.Workspace);
        string secret = new('A', 43);
        int id = 2;
        foreach (var text in new[] { "/live share", "/q add /live watch", "prefix hermes-live:" + secret })
        {
            editor.Request(++id, "session/prompt", new
            {
                sessionId, prompt = new[] { new { type = "text", text } }
            });
            var error = (await editor.Reply(id)).GetProperty("error");
            Assert.Equal(-32602, error.GetProperty("code").GetInt32());
            Assert.DoesNotContain(secret, error.ToString());
        }
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task EditorCannotSendLocalWorktreeControls()
    {
        using var f = new CliFixture();
        await using var editor = new Editor(f);
        string sessionId = await editor.Start(f.Workspace);
        editor.Request(3, "session/prompt", new
        {
            sessionId, prompt = new[] { new { type = "text", text = "/worktree new demo" } }
        });
        var error = (await editor.Reply(3)).GetProperty("error");
        Assert.Equal(-32602, error.GetProperty("code").GetInt32());
        Assert.Contains("private local terminal", error.GetProperty("message").GetString());
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task EditorInputCannotLiftLocalPauseOrRevealItsReason()
    {
        using var f = new CliFixture();
        await using var editor = new Editor(f);
        string sessionId = await editor.Start(f.Workspace);
        await f.Ok("pause", "--reason", "operator-private");
        var prompt = new { sessionId, prompt = new[] { new { type = "text", text = "/pause off" } } };
        editor.Request(3, "session/prompt", prompt);
        var error = (await editor.Reply(3)).GetProperty("error");
        Assert.Equal(-32000, error.GetProperty("code").GetInt32());
        Assert.Contains("paused", error.GetProperty("message").GetString());
        Assert.DoesNotContain("operator-private", error.ToString());
        Assert.True((await f.Ok("pause", "status", "--json")).Json.GetProperty("paused").GetBoolean());
        Assert.Empty(f.Requests);
        await f.Ok("resume");
        editor.Request(4, "session/prompt", prompt);
        Assert.Equal("end_turn", (await editor.Reply(4)).GetProperty("result").GetProperty("stopReason").GetString());
        Assert.Equal("/pause off", Assert.Single(f.Requests).Messages[^1].Content);
    }

    [Fact]
    public async Task EditorCanOpenPromptResumeAndReplayWithoutPrivateMessages()
    {
        using var f = new CliFixture();
        await using var editor = new Editor(f);
        string sessionId = await editor.Start(f.Workspace);
        editor.Request(3, "session/prompt", new
        {
            sessionId,
            prompt = new object[]
            {
                new { type = "text", text = "read context" },
                new { type = "resource", resource = new { uri = "file:///example.md", text = "provided body" } }
            }
        });
        Assert.Equal("end_turn", (await editor.Reply(3)).GetProperty("result").GetProperty("stopReason").GetString());
        var request = Assert.Single(f.Requests);
        Assert.Contains("provided body", request.Messages.Last().Content);
        Assert.DoesNotContain("profile-private", request.Messages.First().Content);
        Assert.DoesNotContain(request.Tools, t => t.Name is "terminal" or "memory" or "session_search");
        Assert.Contains(editor.Seen, value => value.ToString().Contains("agent_message_chunk"));
        editor.Request(4, "session/close", new { sessionId });
        await editor.Reply(4);
        editor.Request(5, "session/load", new { cwd = f.Workspace, sessionId });
        Assert.True((await editor.Reply(5)).TryGetProperty("result", out _));
        Assert.Contains(editor.Seen, j => j.ToString().Contains("user_message_chunk"));
        Assert.DoesNotContain(editor.Seen, j => j.ToString().Contains("private"));
        editor.Request(6, "session/new", new { cwd = f.Root });
        Assert.Equal(-32602, (await editor.Reply(6)).GetProperty("error").GetProperty("code").GetInt32());
        editor.Request(7, "session/new", new { cwd = f.Workspace, mcpServers = new[] { new { name = "unknown" } } });
        Assert.True((await editor.Reply(7)).TryGetProperty("error", out _));
    }

    [Theory]
    [InlineData("allow_once", true)]
    [InlineData("reject_once", false)]
    [InlineData("unknown", false)]
    public async Task FileChangesAreBoundToOneExplicitReply(string optionId, bool allowed)
    {
        using var f = new CliFixture();
        f.Answer = (request, _) => Task.FromResult(request.Messages.Last().Role == "tool"
            ? new ChatMessage("assistant", "Done.")
            : new ChatMessage("assistant", "", [new("edit1", "write_file", """{"path":"sample.md","content":"new"}""")]));
        await using var editor = new Editor(f);
        string sessionId = await editor.Start(f.Workspace);
        editor.Request(3, "session/prompt", new { sessionId, prompt = new[] { new { type = "text", text = "edit" } } });
        var approval = await editor.Until(j => j.TryGetProperty("method", out var value) && value.GetString() == "session/request_permission");
        Assert.Equal("edit1", approval.GetProperty("params").GetProperty("toolCall").GetProperty("toolCallId").GetString());
        string file = Path.Combine(f.Workspace, "sample.md");
        Assert.False(File.Exists(file));
        editor.Send(new { jsonrpc = "2.0", id = approval.GetProperty("id"), result = new { outcome = new { outcome = "selected", optionId } } });
        Assert.True((await editor.Reply(3)).TryGetProperty("result", out _));
        Assert.Equal(allowed, File.Exists(file));
        Assert.Equal(!allowed, f.Requests.Last().Messages.Last(m => m.Role == "tool").IsError);
    }

    [Fact]
    public async Task CancellationCanArriveWhileWaitingForProvider()
    {
        using var f = new CliFixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Answer = async (_, token) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new("assistant", "unreachable");
        };
        await using var editor = new Editor(f);
        string sessionId = await editor.Start(f.Workspace);
        editor.Request(3, "session/prompt", new { sessionId, prompt = new[] { new { type = "text", text = "wait" } } });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(15), f.Token);
        editor.Request(null, "session/cancel", new { sessionId });
        Assert.Equal("cancelled", (await editor.Reply(3)).GetProperty("result").GetProperty("stopReason").GetString());
    }
}
