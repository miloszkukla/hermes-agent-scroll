using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Hermes.Application;
using Hermes.Desktop.ViewModels;
using Hermes.Routines;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private readonly ConditionalWeakTable<AgentHost, IReadOnlyList<RoutineSuggestion>> _shownSuggestions = new();

    private static bool TemplateControl(ReadOnlySpan<char> line) =>
        Matches(line, "/blueprint") || Matches(line, "/bp") ||
        Matches(line, "/suggestions") || Matches(line, "/suggest");

    private async Task TemplateControlAsync(ChatViewModel chat, string? draft, bool suggestions = false)
    {
        if (_current != chat || _closing || _checkingClose || chat.Submitting) return;
        if (_gateway != null || chat.Remote || chat.ApiManaged || chat.IsGroup || chat.RunsLocalModel ||
            chat.Removed || chat.Archived || chat.Busy)
        {
            chat.Warning = "Review automations in an idle private chat on this device.";
            return;
        }
        var host = _host;
        var token = _lifetime.Token;
        bool Current() => !_closing && !_checkingClose && !chat.Removed && _current == chat && _host == host &&
            _gateway == null && !chat.Busy && !chat.ApiManaged && !chat.Archived &&
            (draft == null || chat.Draft == draft);
        chat.Warning = null;
        chat.Submitting = true;
        try
        {
            string argument = "";
            if (draft != null)
            {
                string text = draft.TrimStart();
                if (text.IndexOfAny(['\r', '\n']) >= 0)
                    throw new ArgumentException("Enter automation commands on a single line.");
                suggestions = Matches(text, "/suggestions") || Matches(text, "/suggest");
                var parts = text.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 2) argument = parts[1];
            }

            string? notice;
            if (suggestions)
            {
                var command = SuggestionCommand.Parse(argument);
                notice = command.Action == SuggestionAction.List
                    ? await BrowseSuggestionsAsync(host, chat, Current, token)
                    : await SuggestionActionAsync(host, chat, command, Current, token);
            }
            else notice = await BlueprintAsync(host, BlueprintCommand.Parse(argument), Current, token);
            if (notice == null || !Current()) return;
            if (draft != null) await RestoreCommandDraftAsync(chat, draft.TrimStart());
            if (_host == host && !chat.Removed) chat.ShowNotice(notice.Length == 0 ? null : notice);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_host == host && !_closing) chat.Warning = Ui.Error(ex);
        }
        finally { chat.Submitting = false; }
    }

    private async Task<string?> ApproveRoutineAsync(AgentHost host, RoutinePreview preview, Func<bool> current,
        CancellationToken token)
    {
        if (!current()) return null;
        bool send = preview.Draft.Delivery != null;
        var sheet = new Sheet("Review routine", send ? "Schedule delivery" : "Create routine", 760, 630);
        sheet.Form.Children.Add(Ui.Label(send ? "EXTERNAL DELIVERY   ·   Check the recipient and prompt." :
            "LOCAL INBOX   ·   Check the schedule and prompt.", "signal"));
        ShowReviewText(sheet, preview.Content, "Routine preview", 19);
        if (!await sheet.OpenAsync(this, sheet.Cancel, token) || !current()) return null;
        string id = host.CommitRoutine(preview);
        return $"Scheduled {preview.Draft.Name}. Open Routines to manage it. ID {id}";
    }
}
