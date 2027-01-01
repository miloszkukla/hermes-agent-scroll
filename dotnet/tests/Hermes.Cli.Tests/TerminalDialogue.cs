using System.Threading.Channels;

namespace Hermes.Cli.Tests;

/// <summary>Drive a terminal one response at a time without timing assumptions about background work.</summary>
internal sealed class TerminalDialogue : StringWriter
{
    private sealed class InputLines : TextReader
    {
        private readonly Channel<string> _lines = Channel.CreateUnbounded<string>();
        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
            await _lines.Reader.WaitToReadAsync(cancellationToken) ? await _lines.Reader.ReadAsync(cancellationToken) : null;

        internal void Send(string value) => Assert.True(_lines.Writer.TryWrite(value));
        protected override void Dispose(bool disposing) => _lines.Writer.TryComplete();
    }

    private readonly InputLines _input = new();
    private readonly Lock _gate = new();
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _offset;
    internal TextReader Input => _input;

    internal void Send(params string[] values)
    {
        foreach (var value in values) _input.Send(value);
    }

    public override void Write(string? value)
    {
        lock (_gate)
        {
            base.Write(value);
            _changed.TrySetResult();
            _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public override void WriteLine(string? value) => Write(value + NewLine);

    internal async Task<string> ExpectAsync(string marker)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        while (true)
        {
            Task signal;
            lock (_gate)
            {
                string screen = ToString();
                if (screen.IndexOf(marker, _offset, StringComparison.Ordinal) is >= 0 and var at)
                {
                    int start = _offset;
                    _offset = at + marker.Length;
                    return screen[start.._offset];
                }
                signal = _changed.Task;
            }
            try { await signal.WaitAsync(limit.Token); }
            catch (OperationCanceledException) { lock (_gate) Assert.Fail($"Waiting for {marker}\n{this}"); }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _input.Dispose();
        base.Dispose(disposing);
    }
}
