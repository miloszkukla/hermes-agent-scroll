using Hermes.Application;
using Hermes.Context;
using Hermes.Gateway;

namespace Hermes.Cli;

// Only the terminal loop publishes results. A side call can outlive a turn but never a chat switch.
internal sealed class TerminalSideQuestions(TextWriter terminal, CancellationToken lifetime) : IDisposable
{
    internal Task<string>? Pending { get; private set; }
    internal TerminalJobs Jobs { get; } = new(terminal);
    internal CancellationToken Lifetime => lifetime;
    private CancellationTokenSource? _waiting;
    private Task? _either, _lastQuestion, _lastJob;

    internal Task? Ready
    {
        get
        {
            if (Jobs.Pending is not { } job) return Pending;
            if (Pending == null) return job;
            if (Pending != _lastQuestion || job != _lastJob)
                _either = Task.WhenAny(_lastQuestion = Pending, _lastJob = job);
            return _either;
        }
    }

    internal void PublishReady()
    {
        _either = _lastQuestion = _lastJob = null;
        Publish();
        if (!lifetime.IsCancellationRequested) Jobs.Publish();
    }

    internal async Task StartAsync(Func<CancellationToken, Task<string>> ask, bool background)
    {
        if (Pending != null)
        {
            terminal.WriteLine("A side question is already pending. Use /btw --cancel to stop waiting.");
            return;
        }
        lifetime.ThrowIfCancellationRequested();
        _waiting = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        _waiting.CancelAfter(TimeSpan.FromMinutes(3));
        Pending = ObserveAsync(ask, _waiting.Token);
        if (!Pending.IsCompleted)
        {
            terminal.WriteLine(background ? "Answering a side question. Use /btw --cancel to stop waiting." :
                "Answering a side question.");
            if (background) return;
        }
        await Pending;
        Publish();
    }

    private static async Task<string> ObserveAsync(Func<CancellationToken, Task<string>> ask, CancellationToken token)
    {
        try
        {
            string text = await ask(token).WaitAsync(token);
            token.ThrowIfCancellationRequested();
            return string.IsNullOrWhiteSpace(text) ? "No side answer was returned." :
                "Side answer\n  │ " + text.Replace("\n", "\n  │ ");
        }
        catch (SideQuestionBusyException) { return "A side question is already running in this chat."; }
        catch (DispatchPausedException) { return "Side question unavailable while paused."; }
        catch (GatewayRpcException ex) when (ex.Code == -32601) { return "This gateway does not support side questions."; }
        catch (GatewayRpcException) { return "The gateway declined the side question."; }
        catch (GatewaySideQuestionException) { return "The gateway did not confirm the side answer. No automatic retry."; }
        catch (OperationCanceledException) { return "Stopped waiting for a side answer."; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return "Side question unavailable. Check this conversation and its selected provider.";
        }
    }

    internal void Publish()
    {
        if (Pending is not { IsCompletedSuccessfully: true } ready) return;
        Pending = null;
        _waiting?.Dispose();
        _waiting = null;
        if (!lifetime.IsCancellationRequested)
            terminal.WriteLine("\n" + ready.Result);
    }

    internal void Cancel(bool notify = false)
    {
        _either = _lastQuestion = _lastJob = null;
        if (_waiting == null)
        {
            if (notify) terminal.WriteLine("No side question is pending.");
            return;
        }
        Pending = null;
        _ = StopAsync(_waiting);
        _waiting = null;
        if (notify) terminal.WriteLine("Stopped waiting for the side answer. The provider may still finish.");

        static async Task StopAsync(CancellationTokenSource waiting)
        {
            try { await waiting.CancelAsync().ConfigureAwait(false); }
            catch (AggregateException) { }
            finally { waiting.Dispose(); }
        }
    }

    public void Dispose()
    {
        Cancel();
        Jobs.Detach();
    }
}

public sealed partial class CliApplication
{
    private const string SideUsage = "Use /btw QUESTION to ask about this chat separately or /btw --cancel to stop waiting.";

    private async Task SideQuestionAsync(TerminalSideQuestions questions, string? id, string argument,
        GatewayClient? gateway = null, string? model = null, bool active = false)
    {
        if (!CanAsk || ReferenceEquals(diagnostics, Console.Error) && Console.IsErrorRedirected ||
            !active && _editor?.RestoredSteering == true)
        {
            diagnostics.WriteLine("Use an interactive terminal to ask a side question.");
            return;
        }
        if (argument.Equals("--cancel", StringComparison.OrdinalIgnoreCase))
        {
            questions.Cancel(notify: true);
            return;
        }
        if (string.IsNullOrWhiteSpace(argument) || argument.StartsWith("--", StringComparison.Ordinal))
        {
            diagnostics.WriteLine(SideUsage);
            return;
        }
        if (id == null)
        {
            diagnostics.WriteLine("Send a message or resume a chat before asking a side question.");
            return;
        }
        if (!TerminalText.ValidNote(argument))
        {
            diagnostics.WriteLine("Use plain text up to 4,000 characters and 8,192 UTF-8 bytes for a side question.");
            return;
        }
        if (WorkspaceReferences.HasReferences(argument) || AttachedContext.IsExpanded(argument))
        {
            diagnostics.WriteLine("Side questions accept text only. Send workspace references in a reviewed main turn.");
            return;
        }
        string[] secrets;
        try
        {
            secrets = TerminalSecrets();
            if (SecretRedactor.Redact(argument, secrets) != argument)
            {
                diagnostics.WriteLine("Remove sensitive text before asking a side question.");
                return;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            diagnostics.WriteLine("Could not check the side question for credentials. No question was sent.");
            return;
        }
        await questions.StartAsync(async token =>
        {
            var answer = gateway == null
                ? await _host.AskSideQuestionAsync(id, argument, token, model)
                : (await gateway.AskSideQuestionAsync(id, argument, token)).Text;
            return TerminalText.Visible(answer, secrets, 16_384, multiline: true);
        }, _editor != null);
    }
}
