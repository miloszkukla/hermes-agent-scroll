using Hermes.Application;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private const string ModelControlRefusal =
        "Command unavailable. Type /model or /reasoning at the idle prompt of a private local chat.";

    internal static void GuardModelControl(string text)
    {
        if (ControlReason(text, null) == ModelControlRefusal) throw new ArgumentException(ModelControlRefusal);
    }

    private async Task SessionModelAsync(Conversation chat, string line, string action, string argument, CancellationToken token)
    {
        if (!PrivateWriteTerminal || _args.Json || _args.StreamJson || line.Any(char.IsControl))
            throw new InvalidOperationException(ModelControlRefusal);
        var command = ModelOptionsCommand.Parse(action, argument);
        string current = chat.Model ?? chat.Session?.Model ?? _host.Settings.Model;
        if (command.Status)
        {
            output.WriteLine(Clean(current));
            output.WriteLine(ReasoningStatus(chat));
            output.WriteLine(command.Reasoning ? ModelOptionsCommand.ReasoningUsage : ModelOptionsCommand.Usage);
            return;
        }
        if (command.Reasoning && command.Reset)
        {
            chat.Reasoning = null;
            output.WriteLine(ReasoningStatus(chat));
            return;
        }
        if (chat.Permit != null || chat.Session != null && _host.Store.QueuedInputs(chat.Session.Id).Count != 0)
            throw new InvalidOperationException("Resolve the held queue before changing the model or reasoning.");
        if (chat.Held != null || chat.ReferenceDraft != null ||
            chat.Session is { } session && (chat.BusyDrafts.ContainsKey(session.Id) || chat.Parked.ContainsKey(session.Id)))
            throw new InvalidOperationException("Resolve the pending /draft before changing the model or reasoning. Use /draft discard to drop it.");
        if (command.Effort != null)
        {
            if (ReferenceEquals(input, Console.In) && _editor == null) throw new InvalidOperationException(ModelControlRefusal);
            if (chat.Fast != null) throw new InvalidOperationException("Use /fast off before selecting session reasoning.");
            if (!string.IsNullOrEmpty(chat.Skill) || chat.Files.Count != 0)
                throw new InvalidOperationException("Resolve pending input before changing reasoning.");
        }
        if (command.Pick)
        {
            var name = await PickModelAsync(_host.Settings, current, token);
            if (name == null) return;
            command = command.Select(name);
        }
        var review = _host.ReviewModelOptions(chat.Session?.Id, current, chat.Workspace, command);
        if (review.NeedsConfirmation)
        {
            if (ReferenceEquals(input, Console.In) && _editor == null) throw new InvalidOperationException(ModelControlRefusal);
            PrintTerminalPreview(review.Details);
            DiscardTerminalInput(token);
            if (!await ConfirmOnceAsync("Use these settings in this private chat and accept possible changes to charges?", token))
            {
                diagnostics.WriteLine("Model and reasoning unchanged.");
                return;
            }
        }
        token.ThrowIfCancellationRequested();
        var result = _host.ConfirmModelOptions(review, confirmed: review.NeedsConfirmation);
        if (!command.Reasoning)
        {
            chat.Questions.Cancel();
            chat.Fast = null;
            chat.Model = result.Model;
            chat.Session = result.Session;
            chat.SessionModel = command.Session || command.Effort != null || command.Reset;
        }
        chat.Reasoning = result.Reasoning;
        output.WriteLine(Clean(result.Model));
        output.WriteLine(ReasoningStatus(chat));
    }

    private string ReasoningStatus(Conversation chat)
    {
        if (chat.Reasoning != null) return $"Direct reasoning • {chat.Reasoning.Effort} for this private chat only.";
        string? configured = _host.Settings.Effort;
        return "Reasoning • " + (string.IsNullOrEmpty(configured) ? "provider default" :
            ModelOptionsCommand.IsLevel(configured) ? "configured " + configured : "configured value");
    }

    private ReasoningSelection? DirectReasoning(Conversation chat, string? question, bool typed)
    {
        if (chat.Reasoning == null) return null;
        if (DirectText(chat, question, typed)) return chat.Reasoning;
        diagnostics.WriteLine("Using configured reasoning for this input.");
        return null;
    }
}
