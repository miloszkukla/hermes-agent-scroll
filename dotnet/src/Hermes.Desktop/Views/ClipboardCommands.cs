using System.Globalization;
using Avalonia.Input.Platform;
using Hermes.Application;
using Hermes.Core;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private const string ClipboardHint = "Use /copy or /paste directly in an idle private chat. Nothing was sent.";

    private static bool ClipboardCommand(ReadOnlySpan<char> line) =>
        Matches(line, "/copy") || Matches(line, "/paste");

    private async Task ClipboardAsync(ChatViewModel chat, string? draft = null)
    {
        if (chat.Busy || chat.Submitting || chat.DraftConflict || !chat.HasComposer || chat.IsGroup ||
            chat.Remote || chat.RunsLocalModel || _gateway != null || _current != chat || _closing || _checkingClose ||
            chat.WorkingElsewhere || _live?.Chat == chat)
        {
            chat.Warning = ClipboardHint;
            return;
        }
        var original = chat.Draft;
        var id = chat.Id;
        var host = _host;
        bool Current() => _current == chat && _host == host && _gateway == null && chat.Id == id && !_closing &&
            !_checkingClose && !chat.Busy && !chat.DraftConflict && !chat.WorkingElsewhere && chat.HasComposer &&
            chat.Draft == original && _live?.Chat != chat;

        var text = draft?.Trim() ?? "/copy";
        bool paste = Matches(text, "/paste");
        string argument = text[(paste ? 6 : 5)..].Trim();
        int? number = null;
        if (!paste && int.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0)
            number = value;
        if (draft?.Any(char.IsControl) == true || argument.Length != 0 && number == null)
        {
            chat.Warning = "Use /copy, /copy NUMBER or /paste. Response numbering starts at 1.";
            return;
        }
        chat.Submitting = true;
        try
        {
            chat.Warning = null;
            string notice;
            if (paste)
            {
                if (chat.Files.Count >= Attachments.Limit) throw new InvalidOperationException("Attach up to five files per turn.");
                var file = await ReadClipboardImageAsync();
                if (!Current()) return;
                AttachToDraft(file);
                notice = "Clipboard image attached to your draft. Review it before sending.";
            }
            else
            {
                if (id == null) throw new InvalidOperationException("There is no response to copy yet.");
                if (Clipboard == null) throw new InvalidOperationException("The clipboard is unavailable.");
                var item = await Task.Run(() => host.Store.ResponseForCopy(id, number), _lifetime.Token);
                if (!Current()) return;
                await Clipboard.SetTextAsync(item.Text);
                notice = $"Copied response {item.Number}.";
            }
            if (!Current()) return;
            if (draft != null) await RestoreCommandDraftAsync(chat, draft.TrimStart());
            chat.ShowNotice(notice);
        }
        catch (OperationCanceledException) when (_closing) { }
        catch (Exception ex) { if (Current()) chat.Warning = Ui.Error(ex); }
        finally { chat.Submitting = false; }
    }
}
