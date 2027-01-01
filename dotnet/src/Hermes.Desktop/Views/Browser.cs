using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Media;
using Hermes.Application;
using Hermes.Core;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private const string BrowserHint =
        "Use /browser directly in a private local chat. Nothing was sent or changed.";
    private const string ReaderOnly =
        "The public reader accepts direct text only. Use /browser disconnect before other work.";

    internal static void DisconnectReader(ChatViewModel chat)
    {
        chat.Browser = null;
        chat.ShowNotice(BrowserCommand.Disconnected);
    }

    internal static bool ReaderControl(string command)
    {
        var line = command.AsSpan().TrimStart();
        return Matches(line, "/browser") || Matches(line, "/pause") || Matches(line, "/stop") ||
            CommandHelp.IsHelp(line) || Matches(line, "/profile") || Matches(line, "/context") ||
            Matches(line, "/ctx") || Matches(line, "/usage") || Matches(line, "/status") ||
            Matches(line, "/agents") || Matches(line, "/tasks") || Matches(line, "/debug") ||
            Matches(line, "/version") || Matches(line, "/new") || Matches(line, "/resume");
    }

    private async Task BrowserAsync(ChatViewModel chat, string? draft = null)
    {
        if (_current != chat || chat.Remote || chat.IsGroup || chat.RunsLocalModel || _gateway != null ||
            !chat.HasComposer || chat.Submitting || _closing || _checkingClose || _settingsOpen)
        {
            chat.Warning = BrowserHint;
            return;
        }

        var host = _host;
        var id = chat.Id;
        var workspace = chat.Workspace;
        var model = chat.Model;
        var original = chat.Draft;
        var token = _lifetime.Token;
        bool Current() => CanManageProfile(chat, host) && !token.IsCancellationRequested && !_settingsOpen &&
            chat.Id == id && chat.Workspace == workspace && chat.Model == model && chat.Draft == original &&
            !chat.DraftConflict && !chat.WorkingElsewhere && !chat.NeedsProviderReview && chat.LocalQueue.Count == 0 &&
            chat.Files.Count == 0 && chat.Fast == null && chat.Reasoning == null && chat.QueuePermit == null &&
            !chat.BusyDraft && !chat.HasBrowser;

        try
        {
            if (draft?.Any(char.IsControl) == true) throw new ArgumentException(BrowserCommand.Usage);
            var action = draft == null
                ? chat.HasBrowser ? BrowserAction.Disconnect : BrowserAction.Connect
                : BrowserCommand.Parse(draft.TrimStart()[8..]);
            chat.Warning = null;
            if (action == BrowserAction.Disconnect) DisconnectReader(chat);
            else if (action == BrowserAction.Status || chat.HasBrowser)
                chat.ShowNotice(chat.Browser?.Status ?? BrowserCommand.Disconnected);
            else
            {
                if (chat.Reasoning != null)
                    throw new InvalidOperationException("Use /reasoning reset before connecting the public reader.");
                if (!Current()) throw new InvalidOperationException(
                    "Use /browser connect in an idle private chat with normal processing, no attachments and an empty queue.");
                chat.Submitting = true;
                var browser = await host.ConnectBrowserAsync(id, workspace, model,
                    (request, ct) => ReviewBrowserAsync(chat, host, null, request, ct), token);
                if (browser == null) return;
                if (!Current())
                {
                    browser.Dispose();
                    throw new InvalidOperationException("The selected conversation changed. Review the reader again.");
                }
                chat.Browser = browser;
            }
            if (draft != null && chat.Draft == draft && _host == host && _current == chat)
                await RestoreCommandDraftAsync(chat, draft.TrimStart());
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { chat.Warning = Ui.Error(ex); }
        finally { chat.Submitting = false; }
    }

    private Task<bool> ReviewBrowserAsync(ChatViewModel chat, AgentHost host, BrowserConnection? browser,
        ApprovalRequest request, CancellationToken token) =>
        OnDispatcherAsync(async () =>
        {
            bool Current() => _current == chat && _host == host && _gateway == null && !_closing && !_checkingClose &&
                !_settingsOpen && !token.IsCancellationRequested && chat.Browser == browser && !chat.Removed &&
                !chat.Archived && !chat.DraftConflict && !chat.NeedsProviderReview &&
                (browser == null || !browser.Closed && browser.SessionId == chat.Id);
            if (!Current()) return false;
            var sheet = browser == null
                ? new Sheet("Connect public reader", "Connect", 680, 500)
                : new Sheet("Review public page", "Share snapshot", 780, 640);
            sheet.Cancel.Content = "Deny";
            sheet.Form.Children.Add(Ui.Label(chat.Title, "section"));
            if (browser != null) sheet.Form.Children.Add(Ui.Label(browser.Destination, "muted"));
            sheet.Form.Children.Add(Ui.Label(request.Description));
            if (browser != null)
            {
                var page = JsonElement.Parse(request.Details);
                var info = new StackPanel { Spacing = 6 };
                info.Children.Add(Ui.Label(page.GetProperty("url").GetString()!, "signal"));
                info.Children.Add(Ui.Label(page.GetProperty("title").GetString()!, "section"));
                info.Children.Add(Ui.Label(page.GetProperty("snapshot").GetString()!));
                var links = page.GetProperty("links");
                if (links.GetArrayLength() > 0)
                {
                    info.Children.Add(Ui.Label("Included links", "muted"));
                    foreach (var link in links.EnumerateArray())
                        info.Children.Add(Ui.Label(link.GetProperty("url").GetString()!));
                }
                sheet.Form.Children.Add(Ui.Field("Untrusted website content", info));
                sheet.Form.Children.Add(Ui.Label("Exact result sent to the model", "section"));
            }
            sheet.Form.Children.Add(new SelectableTextBlock
            {
                FontFamily = Ui.Font("MonoFont"), Text = request.Details, TextWrapping = TextWrapping.Wrap, FontSize = 13
            });
            return await sheet.OpenAsync(this, sheet.Cancel, token) && Current();
        }, token);
}
