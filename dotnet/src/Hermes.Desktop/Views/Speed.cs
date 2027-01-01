using Hermes.Application;
using Hermes.Desktop.ViewModels;
using Hermes.Runtime;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private const string FastHint =
        "Use /fast directly in an idle private chat with an empty queue. Nothing was sent or changed.";

    internal static void ClearSpeed(ChatViewModel chat)
    {
        if (chat.Busy || chat.Submitting) return;
        chat.Fast = null;
        chat.ShowNotice("Speed is normal. No additional service tier will be requested.");
    }

    private async Task FastAsync(ChatViewModel chat, string? draft = null)
    {
        var host = _host;
        if (chat.HasBrowser)
        {
            chat.Warning = ReaderOnly;
            return;
        }
        if (chat.Submitting || chat.Busy || chat.Remote || chat.RunsLocalModel || chat.IsGroup ||
            _gateway != null || _current != chat || _closing || _checkingClose || chat.DraftConflict)
        {
            chat.Warning = FastHint;
            return;
        }
        var original = chat.Draft;
        var id = chat.Id;
        var model = chat.Model;
        var token = _lifetime.Token;
        bool Current() => CanManageProfile(chat, host) && !token.IsCancellationRequested && chat.Id == id &&
            chat.Model == model && chat.Draft == original && !chat.DraftConflict && chat.LocalQueue.Count == 0;
        var argument = draft == null ? "" : draft.TrimStart()[5..].Trim();
        try
        {
            if (draft?.Any(char.IsControl) == true) throw new ArgumentException(FastCommand.Usage);
            var mode = FastCommand.Parse(argument);
            chat.Warning = null;
            if (mode == null && argument.Length > 0)
            {
                if (draft != null) await RestoreCommandDraftAsync(chat, draft.TrimStart());
                chat.ShowNotice(chat.Fast == null ? "Speed is normal." : "Selected speed · " + chat.Fast.Summary);
                return;
            }
            if (mode == null)
            {
                chat.Submitting = true;
                var sheet = new Sheet("Processing speed", null, 600, 495);
                sheet.Form.Children.Add(Ui.Label(chat.Fast == null ? "Normal processing" : "Selected · " + chat.Fast.Summary, "section"));
                sheet.Form.Children.Add(Ui.Label("Faster service can cost more. Pick a mode to check availability for this model and review the destination.", "muted"));
                void Option(FastMode choice, string label) =>
                    sheet.Form.Children.Add(Ui.Button(label, (_, _) => { mode = choice; sheet.Close(true); }, "outline"));
                Option(FastMode.Normal, "Normal  ·  Clear the speed preference");
                Option(FastMode.Fast, "Fast  ·  Each direct turn");
                Option(FastMode.Auto, "Auto  ·  First minute of each direct turn");
                Option(FastMode.Cold, "Cold  ·  First minute of a new chat");
                Option(FastMode.Ultrafast, "Ultrafast  ·  Eligible models only");
                if (!await sheet.OpenAsync(this, sheet.Cancel, token) || !Current() || mode == null) return;
            }
            if (mode == FastMode.Normal)
            {
                chat.Fast = null;
                chat.ShowNotice("Speed is normal. No additional service tier will be requested.");
            }
            else
            {
                if (chat.Reasoning != null)
                    throw new InvalidOperationException("Use /reasoning reset before selecting speed.");
                if (!Current() || chat.NeedsProviderReview || chat.WorkingElsewhere)
                    throw new InvalidOperationException(FastHint);
                chat.Submitting = true;
                var review = host.ReviewFastMode(id, model, mode.Value);
                var sheet = new Sheet("Review provider charges", "Use " + FastCommand.Word(mode.Value), 700, 555);
                sheet.Form.Children.Add(Ui.Label("Higher charges may apply", "section"));
                ShowReviewText(sheet, review.Details, "Provider, model, speed and possible charges", 18);
                if (!await sheet.OpenAsync(this, sheet.Cancel, token)) return;
                if (!Current()) throw new InvalidOperationException("The selected conversation changed. Review the speed again.");
                chat.Fast = host.ConfirmFastMode(review);
            }
            if (draft != null && chat.Draft == draft) await RestoreCommandDraftAsync(chat, draft.TrimStart());
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { chat.Warning = Ui.Error(ex); }
        finally { chat.Submitting = false; }
    }
}
