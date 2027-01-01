using System.Text;
using System.Text.Json;

namespace Hermes.Codex;

/// <summary>One ephemeral, text-only thread. Any uncertain operation permanently ends its use.</summary>
internal sealed partial class CodexThread
{
    private const int MaxInput = 128 * 1024;
    private const int MaxOutput = 512 * 1024;
    private const int MaxNotices = 32768;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private readonly ICodexWire _wire;
    private readonly string _id;
    private readonly string _model;
    private readonly HashSet<string> _turns = new(StringComparer.Ordinal);
    private bool _started;
    private int _busy;

    private CodexThread(ICodexWire wire, string id, string model) => (_wire, _id, _model) = (wire, id, model);

    internal static async Task<CodexThread> StartAsync(ICodexWire wire, string model, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(wire);
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(model) || model.Length > 128 || !char.IsAsciiLetterOrDigit(model[0]) ||
            model.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')))
            throw new ArgumentException("Choose a valid Codex model.", nameof(model));
        try
        {
            Drain(wire, null, token);
            var result = await wire.CallAsync("thread/start", new
            {
                model, cwd = "/work", ephemeral = true, approvalPolicy = "never", sandbox = "read-only",
                modelProvider = "openai", allowProviderModelFallback = false, isolatedDynamicTools = true,
                environments = Array.Empty<object>(), dynamicTools = Array.Empty<object>(),
                baseInstructions = "You are a text assistant.",
                developerInstructions = "Respond in plain text. No tools are available."
            }, token).WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var thread = new CodexThread(wire, AcknowledgedThread(result, model), model);
            Drain(wire, thread, token);
            return thread;
        }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Codex did not confirm an isolated text-only thread. Start a new chat.");
        }
    }

    internal async Task<CodexReply> SendAsync(string text, Action<string> delta, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(delta);
        token.ThrowIfCancellationRequested();
        if (!ValidText(text, MaxInput)) throw new ArgumentException("Enter plain text up to 128 KiB.", nameof(text));
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            throw new InvalidOperationException("This Codex thread is busy or closed.");

        Projection? current = null;
        try
        {
            // A late duplicate completion or account change must stop the next prompt before dispatch.
            Drain(_wire, this, token);
            Require(_turns.Count < 4096);
            var result = await _wire.CallAsync("turn/start", new
            {
                threadId = _id, environments = Array.Empty<object>(),
                input = new[] { new { type = "text", text, text_elements = Array.Empty<object>() } }
            }, token).WaitAsync(token).ConfigureAwait(false);
            var turn = Object(result, "turn");
            foreach (var field in result.EnumerateObject()) Require(field.Name == "turn");
            var id = Id(turn, "id");
            Require(_turns.Add(id));
            var accepted = new Projection(_id, id, text);
            accepted.Begin(turn);
            current = accepted;

            // The one wire reader queues notices arriving before the turn/start response. No notice
            // can supply its own authority to choose a thread, a turn, or an interrupt target.
            for (int count = 0; !current.Completed; count++)
            {
                token.ThrowIfCancellationRequested();
                Require(count < MaxNotices);
                var notice = await _wire.ReadAsync(token).WaitAsync(token).ConfigureAwait(false);
                if (!Incidental(notice) && !ThreadNotice(notice, active: true)) current.Observe(notice);
            }
            Drain(_wire, this, token);
            var reply = current.Finish();
            token.ThrowIfCancellationRequested();
            // The live text may be repeated, non-final or withdrawn. Only release the canonical answer.
            delta(reply.Text);
            Volatile.Write(ref _busy, 0);
            return reply;
        }
        catch (Exception)
        {
            // Keep the thread retired even after an apparently successful interrupt. Its owner closes
            // the entire process. Neither a server diagnostic nor an input fragment escapes here.
            if (token.IsCancellationRequested)
            {
                if (current is { Completed: false }) await InterruptAsync(current.Id).ConfigureAwait(false);
                throw new OperationCanceledException(token);
            }
            throw new InvalidOperationException("Codex could not confirm a complete text-only reply. Start a new chat.");
        }
    }

    private async Task InterruptAsync(string turnId)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(750));
        try
        {
            await _wire.CallAsync("turn/interrupt", new { threadId = _id, turnId }, stop.Token)
                .WaitAsync(stop.Token).ConfigureAwait(false);
        }
        catch (Exception) { } // Cancellation is final, including an unacknowledged interrupt.
    }

    private static void Drain(ICodexWire wire, CodexThread? owner, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        for (int count = 0; wire.TryRead(out var notice); count++)
        {
            token.ThrowIfCancellationRequested();
            if (count >= 128 || notice == null || !Incidental(notice) && owner?.ThreadNotice(notice, active: false) != true)
                throw new InvalidDataException();
        }
        token.ThrowIfCancellationRequested();
    }

    private static bool Incidental(CodexNotice notice) => notice.Method switch
    {
        "configWarning" => Has(notice.Params, "summary", JsonValueKind.String),
        "remoteControl/status/changed" => Is(notice.Params, "status", "disabled"),
        _ => CodexAccount.IsChatNotice(notice)
    };

    private bool ThreadNotice(CodexNotice notice, bool active)
    {
        var p = notice.Params;
        switch (notice.Method)
        {
            case "thread/started":
                Require(!_started && (_turns.Count == 0 || active && _turns.Count == 1) &&
                    CheckThread(Object(p, "thread"), _model) == _id);
                _started = true;
                return true;
            case "warning":
                Require(Is(p, "threadId", _id) && Missing(p, "turnId") && Has(p, "message", JsonValueKind.String));
                return true;
            case "thread/status/changed":
                Require(Is(p, "threadId", _id) && Missing(p, "turnId"));
                var status = Object(p, "status");
                Require(Idle(status) || active && Is(status, "type", "active") && Empty(status, "activeFlags"));
                return true;
            default:
                return false;
        }
    }

    private static bool ValidText(string? value, int limit)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > limit ||
            value.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n'))) return false;
        try { return Utf8.GetByteCount(value) <= limit; }
        catch (EncoderFallbackException) { return false; }
    }
}
