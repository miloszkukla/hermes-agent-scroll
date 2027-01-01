using Hermes.Application;
using Hermes.Context;
using Hermes.Runtime;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private const string FastRefusal =
        "Type /fast at the idle prompt of a private local chat. Nothing was sent or changed.";

    internal static void GuardFastControl(string text)
    {
        if (ControlReason(text, null) == FastRefusal) throw new ArgumentException(FastRefusal);
    }

    private async Task FastCommandAsync(Conversation chat, string line, string argument, CancellationToken token)
    {
        if (!PrivateWriteTerminal || ReferenceEquals(input, Console.In) && _editor == null ||
            line.Any(char.IsControl) || _args.Json || _args.StreamJson)
            throw new InvalidOperationException(FastRefusal);
        var mode = FastCommand.Parse(argument);
        if (mode == FastMode.Normal)
        {
            chat.Fast = null;
            output.WriteLine("Speed • normal. No speed preference will be requested.");
            return;
        }
        if (mode == null)
        {
            output.WriteLine(chat.Fast == null ? "Speed • normal" : "Selected speed • " + Clean(chat.Fast.Summary));
            output.WriteLine(FastCommand.Usage);
            return;
        }

        if (chat.Reasoning != null) throw new InvalidOperationException("Use /reasoning reset before selecting speed.");
        _host.Pause.EnsureRunning();
        var review = _host.ReviewFastMode(chat.Session?.Id, chat.Model, mode.Value);
        PrintTerminalPreview(review.Details);
        diagnostics.WriteLine("Pastes, history, attachments and queued messages keep their ordinary settings.");
        DiscardTerminalInput(token);
        if (!await ConfirmOnceAsync("Accept possible extra charges for these messages?", token))
        {
            diagnostics.WriteLine("Speed change declined. The previous choice is unchanged.");
            return;
        }
        token.ThrowIfCancellationRequested();
        chat.Fast = _host.ConfirmFastMode(review);
        diagnostics.WriteLine("Selected speed • " + Clean(chat.Fast.Summary));
    }

    // Called only for ordinary input at the idle prompt. A stored choice is never
    // inferred in SubmitConversationAsync, which also handles retries and commands.
    private FastSelection? DirectFastMode(Conversation chat, string? question, bool typed)
    {
        if (chat.Fast is not { } choice) return null;
        if (!DirectText(chat, question, typed))
        {
            diagnostics.WriteLine("No speed preference for this input.");
            return null;
        }
        return choice;
    }

    private bool DirectText(Conversation chat, string? question, bool typed)
    {
        if (!typed || !PrivateWriteTerminal || _editor?.Recalled == true || string.IsNullOrWhiteSpace(question) ||
            question.TrimStart().StartsWith('/') || WorkspaceReferences.HasReferences(question) || AttachedContext.IsExpanded(question) ||
            chat.Files.Count != 0 || !string.IsNullOrEmpty(chat.Skill) || chat.Permit != null || chat.Held != null ||
            chat.ReferenceDraft != null || chat.Rewind != null || chat.Mixture != null || chat.Live != null ||
            chat.Session is { } current && (chat.Parked.ContainsKey(current.Id) || _host.Store.QueuedInputs(current.Id).Count != 0))
            return false;
        return true;
    }
}
