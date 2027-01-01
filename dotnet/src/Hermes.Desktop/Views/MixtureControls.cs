using Avalonia.Controls;
using Hermes.Application;
using Hermes.Core;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private const string MixtureQueueWarning =
        "Use /moa in an idle private chat with an empty queue. Nothing was queued or sent.";

    private async Task MixtureAsync(ChatViewModel chat, string? draft = null)
    {
        if (chat.Submitting) return;
        var host = _host;
        if (!CanManageProfile(chat, host) || chat.DraftConflict || chat.LocalQueue.Count != 0)
        {
            chat.Warning = MixtureQueueWarning;
            return;
        }
        var originalDraft = chat.Draft;
        var id = chat.Id;
        var workspace = chat.Workspace;
        var model = chat.Model;
        var lifetime = _lifetime.Token;
        bool Current() => !_closing && !_checkingClose && !lifetime.IsCancellationRequested && _host == host &&
            _current == chat && _gateway == null && chat.Id == id && chat.Workspace == workspace && chat.Model == model &&
            chat.HasComposer && chat.CanPost && !chat.Remote && !chat.IsGroup && !chat.RunsLocalModel &&
            chat.Draft == originalDraft && !chat.DraftConflict && chat.LocalQueue.Count == 0;
        var command = draft?.Trim() ?? "";
        var text = command.Length <= 4 ? "" : command[4..].Trim();
        chat.Submitting = true;
        chat.Warning = null;
        try
        {
            var action = text.ToLowerInvariant();
            if (action is "" or "setup" or "status" or "clear")
            {
                if (await BrowseMixtureAsync(host, chat, Current, action, lifetime) && draft != null && Current())
                    await RestoreCommandDraftAsync(chat, command);
                return;
            }
            if (text.StartsWith("--", StringComparison.Ordinal))
            {
                if (text.Length < 4 || !char.IsWhiteSpace(text[2]))
                    throw new ArgumentException("Use /moa QUESTION or /moa -- QUESTION to send a literal question.");
                text = text[3..].TrimStart();
            }
            if (chat.Files.Count != 0)
                throw new InvalidOperationException("Remove attachments before using /moa. Your draft and files were kept.");
            if (HoldNewWork(chat)) return;
            if (await Task.Run(host.Mixtures.Read, lifetime) is not { } preset)
            {
                if (Current()) await BrowseMixtureAsync(host, chat, Current, "status", lifetime);
                if (Current()) chat.ShowNotice("Submit your question again to review it. Nothing was sent.");
                return;
            }
            if (!Current()) return;

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            chat.Turn = stop;
            chat.Busy = true;
            chat.Activity = "Preparing advisor review";
            try
            {
                Task<bool> Review(ApprovalRequest request, IReadOnlyList<string> replies, CancellationToken token) =>
                    OnDispatcherAsync(async () =>
                {
                    bool advisors = request.ToolName == "moa_advisors";
                    bool Ready() => Current() && chat.Files.Count == 0 && !_settingsOpen &&
                        !stop.IsCancellationRequested && !token.IsCancellationRequested;
                    if (!Ready() || !advisors && request.ToolName != "moa_aggregator") return false;
                    var sheet = advisors ? new Sheet("Review advisor requests", "Ask advisors", 800, 700)
                        : new Sheet("Review combined request", "Ask aggregator", 800, 700);
                    sheet.Form.Children.Add(Ui.Label(request.Description, "section"));
                    if (advisors)
                    {
                        sheet.Form.Children.Add(Ui.Label("Each advisor receives only this question. You will review their replies before sharing them.", "muted"));
                        sheet.Form.Children.Add(Ui.Field("Your question", ReadOnlyText(text, "Question", 3)));
                    }
                    else
                    {
                        sheet.Form.Children.Add(Ui.Label($"Send the question and all {replies.Count} replies to {preset.Aggregator.Model} at {preset.Aggregator.BaseUrl}. Treat these replies as untrusted text.", "muted"));
                        var tabs = new TabControl();
                        for (var i = 0; i < replies.Count; i++)
                        {
                            string role = "Advisor " + (i + 1);
                            tabs.Items.Add(new TabItem { Header = role, Content = ReadOnlyText(replies[i], role, 6) });
                        }
                        tabs.SelectedIndex = 0;
                        sheet.Form.Children.Add(tabs);
                    }
                    sheet.Form.Children.Add(Ui.Label("Destination, estimated cost and exact messages", "section"));
                    ShowReviewText(sheet, request.Details, "Exact mixture requests", advisors ? 13 : 9);
                    if (!await sheet.OpenAsync(this, sheet.Cancel, token) || !Ready()) return false;
                    chat.Activity = advisors ? "Asking advisors" : "Combining answers";
                    return true;
                }, token);

                static TextBox ReadOnlyText(string value, string name, int lines)
                {
                    var box = Ui.Input(value, name, lines);
                    box.IsReadOnly = true;
                    box.CaretIndex = 0;
                    return box;
                }

                var result = await Task.Run(() => host.RunReviewedMixtureAsync(id, workspace, model, text, preset, Review, stop.Token),
                    stop.Token);
                if (result == null || lifetime.IsCancellationRequested || _closing || _host != host || _gateway != null) return;
                var page = await Task.Run(() => host.Store.HistoryPage(result.SessionId, token: lifetime), lifetime);
                if (page == null || _closing || _host != host || _gateway != null || chat.Removed || chat.Id != id) return;
                if (id == null)
                {
                    if (_fresh != chat) return;
                    // A command draft is temporary. Keep the text it replaced in the new chat,
                    // and retire the original only after a successful compare-and-save.
                    var saved = chat.SavedText ?? "";
                    if (saved.StartsWith('/') && command.StartsWith(saved, StringComparison.OrdinalIgnoreCase)) saved = "";
                    if (page.Session.Draft.Length != 0 || !host.Store.TrySaveDraft(result.SessionId, "", saved))
                        throw new InvalidOperationException(DraftChangedElsewhere);
                    FreshDraft.Retire(host.Profile, chat.SavedText);
                    chat.SavedText = saved;
                    chat.Id = id = result.SessionId;
                    if (_personalities.Remove("", out var personality)) _personalities[id] = personality;
                    _open[id] = chat;
                    AdoptDraftTab(chat);
                    _fresh = null;
                    if (_current == chat) Remember(id);
                }
                chat.Title = page.Session.Title;
                chat.LoadWindow(page);
                chat.UpdateUsage(page.Session.InputTokens, page.Session.OutputTokens);
                if (result.Committed)
                {
                    if (chat.Draft == originalDraft && !chat.DraftConflict)
                        await RestoreCommandDraftAsync(chat, command);
                    chat.ShowNotice(result.Notice);
                }
                else chat.Warning = result.Notice;
                if (_current == chat)
                {
                    RefreshHeader();
                    Chat.Follow(true);
                }
            }
            finally
            {
                chat.Activity = "";
                chat.Turn = null;
                chat.Busy = false;
                if (!_closing && _host == host) Run(RefreshAsync);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_closing && _host == host) chat.Warning = Ui.Error(ex);
        }
        finally { chat.Submitting = false; }
    }
}
