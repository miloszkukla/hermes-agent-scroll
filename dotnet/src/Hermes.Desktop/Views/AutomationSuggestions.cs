using Avalonia.Automation;
using Avalonia.Controls;
using Hermes.Application;
using Hermes.Desktop.ViewModels;
using Hermes.Routines;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private async Task<string?> BrowseSuggestionsAsync(AgentHost host, ChatViewModel chat, Func<bool> current,
        CancellationToken token)
    {
        string? notice = null;
        while (current())
        {
            var pending = await Task.Run(host.Routines.Suggestions, token);
            if (!current()) return null;
            _shownSuggestions.AddOrUpdate(host, pending);
            var sheet = new Sheet("Automation suggestions", null, 778, 660);
            sheet.Form.Children.Add(Ui.Label($"PRIVATE   ·   {host.Profile.Name}   ·   {pending.Count} of 5 pending", "signal"));
            if (notice != null) sheet.Form.Children.Add(Ui.Label(notice));
            sheet.Form.Children.Add(Ui.Label("Review a schedule and prompt before creating a routine. Suggestions never run on their own.", "muted"));
            SuggestionCommand? command = null;
            Button Action(string label, SuggestionAction action, string? id = null, string style = "outline")
            {
                var button = Ui.Button(label, (_, _) =>
                {
                    command = new(action, id);
                    sheet.Close(true);
                }, style);
                if (id != null) AutomationProperties.SetName(button, $"{label} suggestion {id}");
                return button;
            }
            var fromChat = Action("From this chat", SuggestionAction.FromChat);
            fromChat.IsEnabled = chat.Id != null && pending.Count < 5;
            var starters = Action("Starter catalog", SuggestionAction.Catalog);
            starters.IsEnabled = pending.Count < 5;
            var intro = Ui.Label("Choose from four starters or review a recent file task for a possible repeat.", "muted");
            sheet.Form.Children.Add(Ui.Columns(intro, Ui.Row(starters, fromChat), "*,Auto"));
            sheet.Form.Children.Add(new Separator());
            if (pending.Count == 0) sheet.Form.Children.Add(Ui.Label("No suggestions waiting", "section"));
            int number = 0;
            foreach (var item in pending)
            {
                var details = new StackPanel { Spacing = 5 };
                details.Children.Add(Ui.Label($"{++number}. {item.Title}", "section"));
                details.Children.Add(Ui.Label(item.Description));
                details.Children.Add(Ui.Label($"{item.Source}   ·   {item.Draft.Schedule}", "muted"));
                string? reason = host.SuggestionBlocker(item);
                if (reason != null) details.Children.Add(Ui.Label(reason, "muted"));
                var review = Action("Review", SuggestionAction.Accept, item.Id);
                review.IsEnabled = reason == null;
                var buttons = Ui.Row(review, Action("Dismiss", SuggestionAction.Dismiss, item.Id, "flat"));
                sheet.Form.Children.Add(Ui.Columns(details, buttons, "*,Auto"));
            }
            if (host.Routines.AcceptedSuggestionIds().Count != 0)
                sheet.Form.Children.Add(Action("Clear accepted records", SuggestionAction.Clear, style: "flat"));
            sheet.Actions.Children.Insert(0, Ui.Button("Refresh", (_, _) => sheet.Close(true), "outline"));
            if (!await sheet.OpenAsync(this, sheet.Cancel, token) || !current()) break;
            if (command == null) continue;
            try { notice = await SuggestionActionAsync(host, chat, command, current, token); }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException)) { notice = Ui.Error(ex); }
        }
        return notice ?? "";
    }

    private async Task<string?> SuggestionActionAsync(AgentHost host, ChatViewModel chat, SuggestionCommand command,
        Func<bool> current, CancellationToken token)
    {
        bool Active() => current() && !token.IsCancellationRequested;
        async Task<bool> Confirm(string title, string action, string details)
        {
            if (!Active()) return false;
            var sheet = new Sheet(title, action, 725, 590);
            ShowReviewText(sheet, details, title, 18);
            return await sheet.OpenAsync(this, sheet.Cancel, token) && Active();
        }
        if (!Active()) return null;
        var scheduler = host.Routines;
        switch (command.Action)
        {
            case SuggestionAction.Catalog:
                if (!await Confirm("Starter suggestions", "Add suggestions", host.StarterSuggestionReview())) return null;
                int count = host.AddStarterSuggestions().Count;
                return count == 0 ? "No new starters are available. Review pending suggestions with /suggestions." :
                    $"Added {Ui.Quantity(count, "suggestion")}. Review them with /suggestions.";
            case SuggestionAction.Clear:
                var ids = scheduler.AcceptedSuggestionIds();
                if (ids.Count == 0) return "There are no accepted suggestion records.";
                if (!await Confirm("Clear accepted records?", "Clear records",
                    $"Profile   {host.Profile.Name}\nRemove {Ui.Quantity(ids.Count, "receipt")} from suggestion history. " +
                    "These suggestions may be offered again. Existing routines, pending suggestions and dismissals stay in place.\n\n" +
                    string.Join("\n", ids))) return null;
                int cleared = scheduler.ClearAcceptedSuggestions(ids);
                return $"Cleared {Ui.Quantity(cleared, "receipt")}. Existing routines stay scheduled.";
            case SuggestionAction.FromChat:
                if (chat.Id == null) throw new InvalidOperationException("Complete a file task in this chat first.");
                return await host.SuggestRoutineAsync(chat.Id, (request, ct) => OnDispatcherAsync(async () =>
                {
                    if (!Active() || ct.IsCancellationRequested) return false;
                    bool save = request.ToolName == "save_routine_suggestion";
                    var sheet = new Sheet(save ? "Review suggestion" : "Review chat excerpt",
                        save ? "Save suggestion" : "Evaluate once", 750, 620);
                    sheet.Form.Children.Add(Ui.Label(request.Description));
                    ShowReviewText(sheet, request.Details, "Suggestion details", 17);
                    return await sheet.OpenAsync(this, sheet.Cancel, ct) && Active();
                }, ct), token);
        }
        _shownSuggestions.TryGetValue(host, out var shown);
        var selected = host.ResolveSuggestion(command.Reference!, shown);
        if (command.Action == SuggestionAction.Accept)
            return await ApproveRoutineAsync(host, host.PreviewSuggestion(selected), current, token);
        if (command.Action != SuggestionAction.Dismiss)
            throw new InvalidOperationException("Open /suggestions to review pending items.");
        if (!await Confirm("Dismiss suggestion?", "Dismiss",
            $"Profile   {host.Profile.Name}\n{selected.Title}\n{selected.Description}\n" +
            $"{selected.Draft.Schedule}   ·   {selected.Source}\n{selected.Id}\n\n" +
            "This removes the proposal and remembers your decision. Existing routines stay in place.")) return null;
        return scheduler.DismissSuggestion(selected) ? "Dismissed the suggestion." :
            "The suggestion changed. Review the current list.";
    }
}
