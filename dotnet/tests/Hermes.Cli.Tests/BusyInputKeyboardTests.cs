using System.Collections.Concurrent;
using System.Threading.Channels;
using Hermes.Application;
using Hermes.Core;

namespace Hermes.Cli.Tests;

public sealed class BusyInputKeyboardTests
{
    // Each burst is released only after the editor requests another blocking
    // read, so DiscardTypeahead cannot turn a pasted answer into later consent.
    private sealed class Keyboard(CancellationToken token) : IDisposable
    {
        private readonly BlockingCollection<string> _lines = new();
        private readonly Queue<ConsoleKeyInfo> _batch = new();
        internal TerminalPaste Input => new(Read, () => _batch.Count > 0);

        private ConsoleKeyInfo Read()
        {
            if (_batch.Count == 0)
                foreach (char c in _lines.Take(token))
                    _batch.Enqueue(new(c, c switch { '\r' => ConsoleKey.Enter, '\u001b' => ConsoleKey.Escape, _ => 0 },
                        false, false, false));
            return _batch.Dequeue();
        }

        internal void Send(string text) => _lines.Add(text, token);
        public void Dispose() => _lines.Dispose();
    }

    private sealed class Screen(CancellationToken token) : StringWriter
    {
        private readonly Channel<string> _updates = Channel.CreateUnbounded<string>();
        public override void Write(string? value)
        {
            if (value != null) _updates.Writer.TryWrite(value);
            base.Write(value);
        }

        public override void WriteLine(string? value)
        {
            if (value != null) _updates.Writer.TryWrite(value);
            base.WriteLine(value);
        }

        public override void Write(System.Text.StringBuilder? value)
        {
            if (value != null) _updates.Writer.TryWrite(value.ToString());
            base.Write(value);
        }

        internal async Task WaitAsync(string text)
        {
            while (!(await _updates.Reader.ReadAsync(token)).Contains(text, StringComparison.Ordinal)) { }
        }
    }

    [Theory]
    [InlineData(BusyInputMode.Queue)]
    [InlineData(BusyInputMode.Steer)]
    [InlineData(BusyInputMode.Interrupt)]
    public async Task OrdinaryTypingAffectsOnlyTheOriginalPhysicalTurn(BusyInputMode mode)
    {
        using var f = new CliFixture();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        using var keys = new Keyboard(token);
        using var display = new Screen(token);
        using var output = new StringWriter();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        host.BusyInput.Select(mode);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Answer = async (request, ct) =>
        {
            if (request.Messages.Last(m => m.Role == "user").Content == "start")
            {
                first.TrySetResult();
                await gate.Task.WaitAsync(ct);
            }
            else second.TrySetResult();
            return new ChatMessage("assistant", "ok");
        };
        var app = new CliApplication(TextReader.Null, output, display, true, f.CreateProvider)
        {
            InputKeys = keys.Input, GetApiKey = () => f.ApiKey
        };
        var run = app.RunAsync(["--home", f.Root, "chat", "--yes"], token);
        try
        {
            keys.Send("start\r");
            await first.Task.WaitAsync(token);
            await display.WaitAsync("Busy input ·");
            keys.Send("second\r");
            if (mode == BusyInputMode.Interrupt)
            {
                await display.WaitAsync("Stopping this turn");
                await display.WaitAsync("Turn interrupted");
                Assert.Single(f.Requests);
                keys.Send("/draft\r");
                await display.WaitAsync("Allow once?");
                keys.Send("n\r");
                await display.WaitAsync("Input kept");
                Assert.Single(f.Requests);
                keys.Send("/draft\r");
                await display.WaitAsync("Allow once?");
                keys.Send("y\r");
            }
            else
            {
                await display.WaitAsync(mode == BusyInputMode.Queue ? "Queued message" : "Steering note queued");
                Assert.Single(f.Requests);
                gate.SetResult();
            }
            await second.Task.WaitAsync(token);
            await display.WaitAsync("you");
            keys.Send("/quit\r");
            Assert.Equal(0, await run.WaitAsync(token));
            var id = Assert.Single(host.Store.List()).Id;
            Assert.Equal(["start", "second"], host.Store.Messages(id).Where(m => m.Role == "user").Select(m => m.Content));
            Assert.Empty(host.Store.QueuedInputs(id));
            Assert.Equal(2, f.Requests.Count);
        }
        finally
        {
            gate.TrySetResult();
            await deadline.CancelAsync();
            await run;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PastedCommandsAndLateEnterCannotInterruptOrSend(bool paste)
    {
        using var f = new CliFixture();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        using var keys = new Keyboard(token);
        using var display = new Screen(token);
        using var output = new StringWriter();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        host.BusyInput.Select(BusyInputMode.Interrupt);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Answer = async (_, ct) =>
        {
            await gate.Task.WaitAsync(ct);
            return new ChatMessage("assistant", "Finished");
        };
        var app = new CliApplication(TextReader.Null, output, display, true, f.CreateProvider)
        {
            InputKeys = keys.Input, GetApiKey = () => f.ApiKey
        };
        var run = app.RunAsync(["--home", f.Root, "chat", "--yes"], token);
        try
        {
            keys.Send("start\r");
            await display.WaitAsync("Busy input ·");
            var id = Assert.Single(host.Store.List()).Id;
            keys.Send(paste ? "\u001b[200~/q add pasted\u001b[201~\r" : "typedlate");
            await display.WaitAsync(paste ? "Pasted input cannot control a running turn" : "typedlate");
            gate.SetResult();
            if (!paste)
            {
                while (!host.Store.Messages(id).Any(row => row.Role == "assistant" && row.Content == "Finished"))
                    await Task.Delay(10, token);
                keys.Send("\r");
                await display.WaitAsync("could not be applied");
            }
            await display.WaitAsync("you");
            keys.Send("/draft\r");
            if (paste) await display.WaitAsync("cannot run from /draft");
            else
            {
                await display.WaitAsync("Allow once?");
                keys.Send("n\r");
            }
            await display.WaitAsync("you");
            keys.Send("/draft discard\r");
            await display.WaitAsync("Discarded this chat");
            keys.Send("/quit\r");
            Assert.Equal(0, await run.WaitAsync(token));
            Assert.Equal(["start", "Finished"], host.Store.Messages(id)
                .Where(row => row.Role is "user" or "assistant").Select(row => row.Content));
            Assert.Single(f.Requests);
            Assert.Empty(host.Store.QueuedInputs(id));
        }
        finally
        {
            gate.TrySetResult();
            await deadline.CancelAsync();
            await run;
        }
    }
}
