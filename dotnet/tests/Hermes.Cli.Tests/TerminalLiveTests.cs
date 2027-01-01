using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Hermes.Application;

namespace Hermes.Cli.Tests;

public sealed class TerminalLiveTests
{
    private static readonly string Invitation = LiveReplyShare.InvitationPrefix + new string('A', 43);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("/live share")]
    [InlineData("  /LIVE watch")]
    [InlineData("/live status")]
    [InlineData("/live stop")]
    [InlineData("/live unknown")]
    [InlineData("/q add /live share")]
    [InlineData("/queue edit 2 /LIVE stop")]
    [InlineData("/s /live watch")]
    public async Task AttendedPrivateEditorIsRequired(string command)
    {
        using var f = new CliFixture();
        Assert.True(TerminalEditor.IsPrivateCommand(command));
        Assert.True(CliApplication.IsWriteControl(command));
        Assert.NotEqual(0, (await f.Run("chat", "-z", command, "--yes")).Code);
        Assert.NotEqual(0, (await f.RunWith(command + "\n", false, "batch")).Code);
        var result = await f.RunWith(command + "\n/quit\n", false, "chat", "--interactive", "--yes");
        Assert.DoesNotContain("single-use invitation", result.Error);
        Assert.DoesNotContain("Invitation ›", result.Error);
        Assert.Empty(f.Requests);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(host.Store.List());
    }

    [Fact]
    public async Task GatewayRefusesInvitationsAndControlsBeforeSendingOrReadingItsQueue()
    {
        using var f = new CliFixture();
        var result = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat"], _ => Task.CompletedTask,
            lines: $"/live share\n/live watch\n/q /live stop\n/s /live status\nopinion {Invitation}\n/exit\n");
        Assert.Equal(0, result.Code);
        Assert.Equal(4, result.Error.Split("Type /live share").Length - 1);
        Assert.Contains("Live invitation ignored", result.Error);
        Assert.DoesNotContain(Invitation[12..], result.Out + result.Error);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task PreviousControlsCannotBecomeLiveSendsOnRetryOrQueueDrain()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = host.CreateChat(workspace: f.Workspace);
        host.Store.Append(chat.Id, new("user", "/live share"));
        host.Store.EnqueueInput(chat.Id, "/live watch", []);
        var result = await f.RunWith("/retry\n/q drain\n/quit\n", true, "chat", "-r", chat.Id, "--yes");
        Assert.Equal(2, result.Error.Split("Type /live share").Length - 1);
        Assert.DoesNotContain("Invitation ›", result.Error);
        Assert.Equal("/live watch", Assert.Single(host.Store.QueuedInputs(chat.Id)).Text);
        Assert.Single(host.Store.Messages(chat.Id));
        Assert.Single(host.Store.List());
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task PastedCredentialCannotEscapeThroughACommandQueueFileOrBatch()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        string id = host.CreateChat("Selected").Id;
        host.Store.SaveDraft(id, "preserve");
        string note = Path.Combine(f.Root, "note.md");
        await File.WriteAllTextAsync(note, "private " + Invitation, Token);
        foreach (var run in new[]
        {
            await f.Run("chat", "--unknown-" + Invitation),
            await f.Run("chat", "--query-file", note),
            await f.Run("chat", "--attach", note, "-z", "inspect"),
            await f.RunWith(JsonSerializer.Serialize(new { id = Invitation, prompt = "test" }), false, "batch"),
            await f.RunWith($"invalid {Invitation}\n/live watch {Invitation}\n/q add {Invitation}\n" +
                $"/attach {note}\n/quit\n", true, "chat", "--resume", id),
        })
            Assert.DoesNotContain(Invitation[12..], run.Out + run.Error);
        Assert.Empty(f.Requests);
        Assert.Empty(host.Store.Messages(id));
        Assert.Empty(host.Store.QueuedInputs(id));
        Assert.Equal("preserve", host.Store.Get(id)?.Draft);
    }

    [Fact]
    public void GuardCatchesPartialOrEmbeddedInvitationsBeforeLayoutAndHistory()
    {
        foreach (string value in new[] { Invitation, "contains " + Invitation, "/btw " + Invitation.ToUpperInvariant(),
            "prefix " + LiveReplyShare.InvitationPrefix + "unfinished" })
        {
            Assert.True(TerminalEditor.IsPrivateCommand(value));
            Assert.True(CliApplication.IsWriteControl(value));
            var layout = TerminalEditor.Layout(value, value.Length, 120, 25);
            Assert.Equal("[live invitation hidden]", Assert.Single(layout.Lines));
        }
        Assert.False(CliApplication.IsWriteControl("Explain /live watch"));
        Assert.False(CliApplication.IsWriteControl("/lively"));
    }

    [Fact]
    public async Task PastedInvitationPreservesCurrentDraftAndDoesNotBecomeHistoryOrSteering()
    {
        using var screen = new Screen();
        screen.Editor.SaveDraft("review draft");
        screen.Editor.StagePaste(Invitation);
        var task = screen.Editor.ReadAsync(Token);
        await screen.Expect("review draft");
        screen.Send(Paste(Invitation) + "\r");
        await screen.Expect("Live invitation ignored");
        await screen.Expect("review draft");
        Assert.False(task.IsCompleted);
        screen.Send("\r");
        Assert.Equal("review draft", await task);
        Assert.DoesNotContain(Invitation[12..], screen.All);
    }

    [Fact]
    public void FramesReplaceAndClearWithoutRegressingAcrossNewAnchors()
    {
        var pending = new LivePreview();
        pending.Accept(new(0, 0, ""));
        pending.Accept(new(1, 0, "missing anchor"));
        pending.Accept(new(2, 1, "old"));
        pending.Accept(new(8, 2, "visible"));
        pending.Accept(new(7, 3, "older revision"));
        pending.Accept(new(9, 1, "older anchor"));
        Assert.True(pending.Frames.TryRead(out var current));
        Assert.Equal(new LiveReplyFrame(8, 2, "visible"), current);
        Assert.False(pending.Frames.TryRead(out _));
        pending.Accept(new(9, 2, ""));
        Assert.True(pending.Frames.TryRead(out var cleared));
        Assert.Empty(cleared.Text);
    }

    [Fact]
    public void LivePreviewBoundsHeightAndHidesSecretsAndTerminalEscapes()
    {
        string value = "original\n" + string.Join('\n', Enumerable.Repeat("middle", 100)) +
            "\nprivate-string \u001b[33m e\u202evil";
        string visible = LivePreview.Body(new(1, 5, value), ["private-string"], 60, 12);
        Assert.DoesNotContain("original", visible);
        Assert.DoesNotContain("private-string", visible);
        Assert.DoesNotContain('\u001b', visible);
        Assert.DoesNotContain('\u202e', visible);
        Assert.True(visible.Split('\n').Length <= 6);
        Assert.Equal("Preview hidden.", LivePreview.Body(new(2, 5, Invitation), [], 60, 12));
        Assert.Equal("Preview hidden.", LivePreview.Body(new(3, 5, new string('é', 32769)), [], 60, 12));
    }

    [Fact]
    public async Task MaskedPasteWaitsForFreshEnterAndOwnerExitLeavesTheViewerReadOnly()
    {
        using var screen = new Screen();
        int calls = 0;
        Action<LiveReplyFrame>? publish = null;
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var view = screen.View.WatchAsync("fixture", (ticket, receive, ct) =>
        {
            calls++;
            Assert.Equal(Invitation, ticket);
            publish = receive;
            receive(new(0, 0, ""));
            return finish.Task.WaitAsync(ct);
        }, [], Token);
        await screen.Expect("Invitation ›");
        screen.Send(Paste(Invitation[12..]));
        await screen.Expect("Invalid invitation");
        screen.Send(Paste(Invitation + "\n/quit"));
        await screen.Expect("Invalid invitation");
        screen.Send(Paste(Invitation) + "\r");
        await screen.Expect("Press Enter to connect");
        Assert.Equal(0, calls);
        screen.Send("\r");
        await screen.Expect("Connected");
        Assert.Equal(1, calls);
        Assert.NotNull(publish);
        publish(new(1, 1, "old answer"));
        await screen.Expect("old answer");
        publish(new(2, 1, "new answer"));
        Assert.DoesNotContain("old answer", await screen.Expect("new answer"));
        publish(new(3, 2, ""));
        Assert.DoesNotContain("new answer", await screen.Expect("waiting for visible"));
        finish.SetResult();
        await screen.Expect("Live view ended");
        screen.Send("ordinary text\r/live stop\r");
        await view.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.DoesNotContain("ordinary text", screen.All);
        Assert.DoesNotContain(Invitation[12..], screen.All);
        Assert.EndsWith("\u001b[?1049l", screen.All);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExitDetachesTheViewerAndDoesNotRevealOwnerErrors(bool fail)
    {
        using var screen = new Screen();
        CancellationToken observed = default;
        var view = screen.View.WatchAsync("fixture", (_, receive, ct) =>
        {
            observed = ct;
            if (fail) throw new IOException("provider-private " + Invitation);
            receive(new(0, 0, ""));
            return Task.Delay(Timeout.Infinite, ct);
        }, [], Token);
        await screen.Expect("Invitation ›");
        screen.Send(Invitation + "\r");
        await screen.Expect("Press Enter to connect.");
        Assert.False(observed.CanBeCanceled);
        screen.Send("\r");
        await screen.Expect(fail ? "View unavailable" : "Connected");
        Assert.False(view.IsCompleted);
        screen.Send("\u001b");
        await view.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.True(observed.IsCancellationRequested);
        Assert.DoesNotContain(Invitation[12..], screen.All);
        Assert.DoesNotContain("provider-private", screen.All);
    }

    private static string Paste(string value) => "\u001b[200~" + value + "\u001b[201~";

    // Feed the real terminal decoder in complete key batches. Only one reader owns it at any point.
    private sealed class Screen : TextWriter
    {
        private readonly Queue<ConsoleKeyInfo> _keys = [];
        private readonly Channel<string> _paint = Channel.CreateUnbounded<string>();
        private readonly StringBuilder _all = new();
        public override Encoding Encoding => Encoding.UTF8;
        internal TerminalEditor Editor { get; }
        internal TerminalLiveScreen View { get; }
        internal string All => _all.ToString();

        internal Screen()
        {
            Editor = new(this, [], new(Next, () => { lock (_keys) return _keys.Count != 0; }));
            View = new(Editor, this);
        }

        private ConsoleKeyInfo Next()
        {
            lock (_keys)
            {
                while (_keys.Count == 0)
                    if (!Monitor.Wait(_keys, TimeSpan.FromSeconds(10))) throw new TimeoutException();
                return _keys.Dequeue();
            }
        }

        internal void Send(string keys)
        {
            lock (_keys)
            {
                foreach (char c in keys)
                    _keys.Enqueue(new(c, c switch
                    {
                        '\u001b' => ConsoleKey.Escape, '\r' => ConsoleKey.Enter, _ => (ConsoleKey)0
                    }, false, false, false));
                Monitor.PulseAll(_keys);
            }
        }

        public override void Write(StringBuilder? value) => Write(value?.ToString());

        public override void Write(string? value)
        {
            if (value == null) return;
            _all.Append(value);
            _paint.Writer.TryWrite(value);
        }

        internal async Task<string> Expect(string expected)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            string value;
            do { value = await _paint.Reader.ReadAsync(timeout.Token); }
            while (!value.Contains(expected, StringComparison.Ordinal));
            return value;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Editor.Dispose();
            base.Dispose(disposing);
        }
    }
}
