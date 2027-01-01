using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using Hermes.Core;
using Hermes.Runtime;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private sealed class LiveProvider(Func<Action<string>, CancellationToken, Task<ChatMessage>> reply) : IChatProvider
    {
        public async Task<ChatMessage> CompleteAsync(IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools, Action<string> onText, Action<TokenUsage>? onUsage = null,
            CancellationToken cancellationToken = default)
        {
            var result = await reply(onText, cancellationToken);
            onUsage?.Invoke(new(5, 2));
            return result;
        }
    }

    private sealed class LiveFrames
    {
        private readonly Channel<LiveReplyFrame> _pending = Channel.CreateUnbounded<LiveReplyFrame>();
        internal readonly ConcurrentQueue<LiveReplyFrame> All = new();

        internal void Receive(LiveReplyFrame frame)
        {
            All.Enqueue(frame);
            _pending.Writer.TryWrite(frame);
        }

        internal async Task<LiveReplyFrame> WaitAsync(Func<LiveReplyFrame, bool> condition, CancellationToken token)
        {
            while (true)
            {
                var frame = await _pending.Reader.ReadAsync(token);
                if (condition(frame)) return frame;
            }
        }
    }

    [Fact]
    public async Task LiveReplySnapshotsReplaceOnlyVisibleAssistantTextAndResetAtEveryCommit()
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(20));
        var token = lifetime.Token;
        const string key = "selected-fixture-value";
        File.WriteAllText(Path.Combine(_workspace, "internal.md"), "private tool receipt");
        var first = Signal();
        var hidden = Signal();
        var tool = Signal();
        var steer = Signal();
        var finish = Signal();
        int calls = 0;
        var provider = new LiveProvider(async (write, ct) =>
        {
            switch (++calls)
            {
                case 1:
                    write("First. <thi");
                    await first.Task.WaitAsync(ct);
                    write("nk source='internal'>private thinking</think> Result: selected-fixture");
                    await hidden.Task.WaitAsync(ct);
                    write("-value.");
                    return new("assistant", "First.", [new("call", "read_file", """{"path":"internal.md"}""")],
                        Reasoning: "private reasoning");
                case 2:
                    await tool.Task.WaitAsync(ct);
                    write("Second.");
                    await steer.Task.WaitAsync(ct);
                    return new("assistant", "Second.");
                default:
                    write("Third.");
                    await finish.Task.WaitAsync(ct);
                    return new("assistant", "Third.");
            }
        });
        using var owner = new AgentHost(_profile, _ => provider);
        owner.ConfigureTemporary(owner.Settings with { Instructions = "private instructions" }, key);
        var id = owner.CreateChat(workspace: _workspace).Id;
        using var sharing = owner.ArmLiveReply(id);
        var frames = new LiveFrames();
        var watching = _host.ObserveLiveReplyAsync(id, sharing.Invitation, frames.Receive, token);
        Assert.Equal(new LiveReplyFrame(0, 0, ""), await frames.WaitAsync(_ => true, token));
        Assert.True(sharing.Connected);
        Assert.Empty(_host.Store.Messages(id));
        using var steering = new TurnSteering();
        var direct = new StringBuilder();
        var callbacks = LiveCallbacks(sharing) with { Delta = part => direct.Append(part), Steering = steering };
        var sending = owner.SendAsync(id, "private question", callbacks, cancellationToken: token);
        try
        {
            var visible = await frames.WaitAsync(f => f.Text == "First. ", token);
            Assert.Equal(_host.Store.Messages(id)[^1].Sequence, visible.BaseSequence);
            Assert.True(_host.ChatInUse(id));
            Assert.Throws<IOException>(() => _host.ArmLiveReply(id));
            first.SetResult();
            await frames.WaitAsync(f => f.Text.EndsWith("Result: ", StringComparison.Ordinal), token);
            hidden.SetResult();
            var reset = await frames.WaitAsync(f => f.Text == "" && f.BaseSequence > visible.BaseSequence &&
                _host.Store.Messages(id).Any(m => m.Sequence == f.BaseSequence && m.Role == "tool"), token);
            Assert.Contains("private tool receipt", _host.Store.Messages(id)[^1].Content);
            tool.SetResult();
            var second = await frames.WaitAsync(f => f.Text == "Second.", token);
            Assert.Equal(reset.BaseSequence, second.BaseSequence);
            Assert.True(steering.TrySubmit("private steer", out var committed));
            steer.SetResult();
            var input = await committed.WaitAsync(token);
            Assert.NotNull(input);
            var third = await frames.WaitAsync(f => f.Text == "Third.", token);
            Assert.Equal(input.Sequence, third.BaseSequence);
            Assert.True(second.Revision < third.Revision);
        }
        finally
        {
            first.TrySetResult();
            hidden.TrySetResult();
            tool.TrySetResult();
            steer.TrySetResult();
            finish.TrySetResult();
        }
        Assert.Equal("Third.", (await sending).Content);
        await watching.WaitAsync(token);
        Assert.True(sharing.Closed);
        Assert.False(sharing.Connected);
        Assert.Equal(3, _host.Store.Usage().Requests);
        Assert.Equal(3, calls);
        Assert.Contains("private thinking", direct.ToString());
        Assert.Contains(key, direct.ToString());
        Assert.DoesNotContain(_host.Store.Messages(id), m => m.Content.Contains("selected-fixture", StringComparison.Ordinal));
        var all = frames.All.ToArray();
        Assert.Equal(all.Select(f => f.Revision).Distinct().Order(), all.Select(f => f.Revision));
        foreach (var frame in all)
        {
            Assert.DoesNotContain("private", frame.Text);
            Assert.DoesNotContain("selected-", frame.Text);
            Assert.DoesNotContain("internal", frame.Text);
            Assert.DoesNotContain("read_file", frame.Text);
            Assert.DoesNotContain("<thi", frame.Text);
        }
    }

    [Theory]
    [InlineData("observer")]
    [InlineData("revoke")]
    [InlineData("viewer-cancel")]
    [InlineData("writer-cancel")]
    public async Task LiveReplyViewerFailureRevocationOrCancellationDoesNotOwnTheWriter(string action)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        using var view = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        using var send = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        var ready = Signal();
        var seen = Signal();
        var finish = Signal();
        var provider = new LiveProvider(async (write, ct) =>
        {
            write("Visible.");
            await finish.Task.WaitAsync(limit.Token);
            ct.ThrowIfCancellationRequested();
            return new("assistant", "Saved exactly once.");
        });
        using var owner = new AgentHost(_profile, _ => provider);
        var id = owner.CreateChat().Id;
        using var sharing = owner.ArmLiveReply(id);
        var watching = _host.ObserveLiveReplyAsync(id, sharing.Invitation, f =>
        {
            if (f.Revision == 0) ready.TrySetResult();
            if (f.Text != "Visible.") return;
            seen.TrySetResult();
            if (action == "observer") throw new ArgumentException("private viewer failure");
        }, view.Token);
        await ready.Task.WaitAsync(limit.Token);
        var sending = owner.SendAsync(id, "direct", LiveCallbacks(sharing), cancellationToken: send.Token);
        try
        {
            await seen.Task.WaitAsync(limit.Token);
            switch (action)
            {
                case "observer":
                    var error = await Assert.ThrowsAsync<IOException>(() => watching);
                    Assert.DoesNotContain("private viewer failure", error.ToString());
                    break;
                case "revoke":
                    sharing.Dispose();
                    await watching.WaitAsync(limit.Token);
                    break;
                case "viewer-cancel":
                    await view.CancelAsync();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watching);
                    break;
                case "writer-cancel":
                    await send.CancelAsync();
                    await watching.WaitAsync(limit.Token);
                    break;
            }
            Assert.False(sending.IsCompleted);
            Assert.True(_host.ChatInUse(id));
        }
        finally { finish.TrySetResult(); }
        if (action == "writer-cancel")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending);
        else
            Assert.Equal("Saved exactly once.", (await sending).Content);
        Assert.Single(owner.Store.Messages(id), m => m.Role == "user");
        Assert.Single(owner.Store.Messages(id), m => m.Role == "assistant");
        Assert.True(sharing.Closed);
        Assert.False(_host.ChatInUse(id));
    }
}
