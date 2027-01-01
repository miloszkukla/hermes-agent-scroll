using Hermes.Application;
using Hermes.Context;
using Hermes.Core;
using Hermes.Routines;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private const string TemplateControlRefusal =
        "Type blueprint and suggestion commands at the idle prompt of a private local chat. Nothing was sent or changed.";

    private static bool IsTemplateCommand(string command) =>
        command is "/blueprint" or "/bp" or "/suggestions" or "/suggest";

    private async Task TemplateCommandAsync(Conversation chat, string command, string argument, CancellationToken token)
    {
        if (!PrivateWriteTerminal || chat.Session != null &&
            _host.Store.Get(chat.Session.Id) is not { ApiManaged: false, Archived: false })
            throw new InvalidOperationException(TemplateControlRefusal);
        token.ThrowIfCancellationRequested();
        if (command is "/blueprint" or "/bp")
            await BlueprintAsync(BlueprintCommand.Parse(argument), token);
        else
            await SuggestionsAsync(chat, SuggestionCommand.Parse(argument), token);
    }

    private async Task BlueprintAsync(BlueprintCommand command, CancellationToken token)
    {
        if (command.Candidates.Count != 1)
        {
            diagnostics.WriteLine(command.Candidates.Count == 0 ? "No matching blueprints. Try /blueprint." : "Routine blueprints");
            foreach (var item in command.Candidates)
            {
                string? reason = _host.BlueprintBlocker(item.Key);
                diagnostics.WriteLine($"  {item.Key}   {item.Title}   •   {item.Description}");
                if (reason != null) diagnostics.WriteLine("    Unavailable here. " + Clean(reason));
            }
            diagnostics.WriteLine("Try /bp custom-reminder or /bp custom-reminder what=\"Take a walk\" time=14:00 recurrence=weekdays");
            return;
        }

        var template = command.Candidates[0];
        diagnostics.WriteLine($"{template.Title}   •   {template.Key}\n{template.Description}");
        if (_host.BlueprintBlocker(template.Key) is { } blocker)
            throw new InvalidOperationException(blocker);
        var values = new Dictionary<string, string>(command.Values, StringComparer.Ordinal);
        var secrets = TerminalSecrets();
        var destinations = new List<string> { "local" };
        try
        {
            foreach (var target in _host.Reports.Destinations(_host.Profile.Name))
                if (!target.Alias.Equals("local", StringComparison.OrdinalIgnoreCase) &&
                    !target.Alias.Equals("origin", StringComparison.OrdinalIgnoreCase))
                    destinations.Add(target.Alias);
        }
        catch (InvalidOperationException)
        {
            diagnostics.WriteLine("Report destinations could not be listed. Check the report configuration or choose local.");
        }
        if (values.Count == 0)
            diagnostics.WriteLine("Enter keeps the displayed default. Type /cancel to leave this form.");
        foreach (var slot in template.Slots)
        {
            bool delivery = slot.Name == "deliver";
            string? fallback = delivery ? "local" : slot.Default;
            if (slot.Type == BlueprintSlotType.Weekdays && !BlueprintCatalog.WeekdayPresets.ContainsKey(fallback ?? ""))
                fallback = null;
            string choices = string.Join(", ", delivery ? destinations : slot.Options);
            string help = delivery ? "local keeps the result in your routine inbox." : slot.Help;
            diagnostics.WriteLine($"{slot.Name} ({slot.Type})   {slot.Label}" +
                (choices.Length == 0 ? "" : $"   {TerminalText.Visible(choices, secrets, 16384)}"));
            if (help.Length > 0) diagnostics.WriteLine("  " + help);
            if (values.ContainsKey(slot.Name)) continue;
            if (command.Values.Count == 0 || !slot.Optional && fallback == null)
            {
                diagnostics.Write($"{slot.Name} [{fallback ?? "required"}] › ");
                diagnostics.Flush();
                DiscardTerminalInput(token);
                string? value = (await ReadLineAsync(token))?.Trim();
                if (value == null || value.Equals("/cancel", StringComparison.OrdinalIgnoreCase))
                {
                    diagnostics.WriteLine("Blueprint cancelled. No routine was created.");
                    return;
                }
                if (value.Length > 0) fallback = value;
            }
            if (fallback == null && !slot.Optional)
                throw new ArgumentException($"Provide a value for {slot.Name}.");
            if (fallback != null) values.Add(slot.Name, fallback);
        }
        if (values.Values.Any(v => SecretRedactor.Redact(v, secrets) != v))
            throw new ArgumentException("Use template fields without credentials.");
        token.ThrowIfCancellationRequested();
        await ReviewRoutineAsync(_host.PreviewBlueprint(template.Key, values), token);
    }

    private async Task ReviewRoutineAsync(RoutinePreview preview, CancellationToken token)
    {
        if (!await ApproveTerminalSelectionAsync(new("create_routine", "Schedule this routine?", preview.Content), token))
        {
            diagnostics.WriteLine("No routine was created.");
            return;
        }
        token.ThrowIfCancellationRequested();
        string id = _host.CommitRoutine(preview);
        diagnostics.WriteLine($"Scheduled routine {id}. Use /cron to inspect your routines.");
    }

    private void ListSuggestions(Conversation chat)
    {
        var items = _host.Routines.Suggestions();
        var secrets = TerminalSecrets();
        diagnostics.WriteLine(items.Count == 0 ? "No pending suggestions. Try /suggestions catalog." : "Pending suggestions");
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            diagnostics.WriteLine($"{i + 1}. {TerminalText.Visible(item.Title, secrets, 200)}   •   {item.Id}");
            diagnostics.WriteLine("   " + TerminalText.Visible(item.Description, secrets, 240));
            if (_host.SuggestionBlocker(item) is { } blocker)
                diagnostics.WriteLine("   Unavailable here. " + TerminalText.Visible(blocker, secrets, 512));
        }
        if (items.Count > 0)
            diagnostics.WriteLine("Use /suggest accept NUMBER or /suggest dismiss NUMBER. An exact ID or full title also works.");
        // Store the displayed objects, never re-evaluate a numbered position against a new list.
        chat.DisplayedSuggestions = items;
    }

    private async Task SuggestionsAsync(Conversation chat, SuggestionCommand command, CancellationToken token)
    {
        switch (command.Action)
        {
            case SuggestionAction.List:
                ListSuggestions(chat);
                return;
            case SuggestionAction.Catalog:
                if (!await ApproveTerminalSelectionAsync(new("add_starters", "Add starter suggestions to this profile?",
                    _host.StarterSuggestionReview()), token))
                {
                    diagnostics.WriteLine("No starter suggestions were added.");
                    return;
                }
                token.ThrowIfCancellationRequested();
                int count = _host.AddStarterSuggestions().Count;
                diagnostics.WriteLine($"Added {count} starter suggestions. Nothing was scheduled.");
                ListSuggestions(chat);
                return;
            case SuggestionAction.FromChat:
                if (chat.Session == null) throw new InvalidOperationException("Complete a chat turn before using /suggestions from-chat.");
                string result = await _host.SuggestRoutineAsync(chat.Session.Id, ApproveTerminalSelectionAsync, token);
                diagnostics.WriteLine(TerminalText.Visible(result, TerminalSecrets(), 4096, multiline: true));
                return;
            case SuggestionAction.Clear:
                await ClearAcceptedAsync(token);
                return;
            case SuggestionAction.Accept:
            case SuggestionAction.Dismiss:
                var item = _host.ResolveSuggestion(command.Reference!, chat.DisplayedSuggestions);
                if (command.Action == SuggestionAction.Dismiss)
                    await DismissSuggestionAsync(item, token);
                else
                    await ReviewRoutineAsync(_host.PreviewSuggestion(item), token);
                return;
            default:
                throw new ArgumentException("Use /suggestions to list the available suggestions.");
        }
    }

    private async Task DismissSuggestionAsync(RoutineSuggestion item, CancellationToken token)
    {
        var secrets = TerminalSecrets();
        string details = $"Profile   {_host.Profile.Name}\nSuggestion   {item.Id}\nSource   {item.Source}\n" +
            TerminalText.Visible(item.Title, secrets, 200) + "\n" + TerminalText.Visible(item.Description, secrets, 4096, multiline: true);
        if (!await ApproveTerminalSelectionAsync(new("dismiss_suggestion", "Dismiss this suggestion?", details), token))
        {
            diagnostics.WriteLine("Dismissal declined.");
            return;
        }
        token.ThrowIfCancellationRequested();
        if (!_host.Routines.DismissSuggestion(item))
            throw new InvalidOperationException("This suggestion has changed. Check /suggestions again.");
        diagnostics.WriteLine($"Dismissed suggestion {item.Id}.");
    }

    private async Task ClearAcceptedAsync(CancellationToken token)
    {
        var ids = _host.Routines.AcceptedSuggestionIds();
        if (ids.Count == 0)
        {
            diagnostics.WriteLine("No accepted suggestions to clear.");
            return;
        }
        string details = $"Profile   {_host.Profile.Name}\nRoutines, dismissals and pending suggestions will stay in place.\n" +
            string.Join('\n', ids.Select(id => $"Suggestion {id}   •   routine {_host.Routines.AcceptedRoutineId(id)}"));
        if (!await ApproveTerminalSelectionAsync(new("clear_accepted_suggestions", "Clear these acceptance records?", details), token))
        {
            diagnostics.WriteLine("No acceptance records were cleared.");
            return;
        }
        token.ThrowIfCancellationRequested();
        diagnostics.WriteLine($"Cleared {_host.Routines.ClearAcceptedSuggestions(ids)} acceptance records.");
    }
}
