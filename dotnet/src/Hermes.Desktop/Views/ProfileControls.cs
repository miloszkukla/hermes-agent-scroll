using Hermes.Application;
using Hermes.Desktop.ViewModels;
using Hermes.Messaging;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private const string ProfileControlHint =
        "Use this command directly in an idle private chat on this device. Nothing was sent or changed.";

    private static bool PlatformControl(ReadOnlySpan<char> line) =>
        Matches(line, "/platforms") || Matches(line, "/platform") || Matches(line, "/gateway");

    private static bool ProfileControl(ReadOnlySpan<char> line) =>
        PlatformControl(line) || Matches(line, "/plugins") || Matches(line, "/billing");

    private async Task ProfileControlAsync(ChatViewModel chat, string command, bool fromDraft = false)
    {
        var host = _host;
        var id = chat.Id;
        var original = chat.Draft;
        var token = _lifetime.Token;
        bool Current() => !token.IsCancellationRequested && CanManageProfile(chat, host) &&
            chat.Id == id && chat.Draft == original && !chat.DraftConflict && !chat.WorkingElsewhere;

        if (chat.Submitting || !Current())
        {
            chat.Warning = ProfileControlHint;
            return;
        }
        chat.Submitting = true;
        chat.Warning = null;
        try
        {
            if (command.Any(char.IsControl)) throw new ArgumentException("Enter one command on a single line.");
            var text = command.Trim();
            if (Matches(text, "/platform") || Matches(text, "/gateway"))
                throw new ArgumentException("This command is retired. Use /platforms instead.");
            if (Matches(text, "/platforms"))
                await PlatformsAsync(host, PlatformControls.Parse(text[10..].Trim()), Current, token);
            else if (Matches(text, "/plugins"))
            {
                if (text.Length != 8)
                    throw new ArgumentException("Use /plugins to inspect installed plugins. Updates are unavailable.");
                await PluginsAsync(host, Current, token);
            }
            else
            {
                var argument = text[8..].Trim();
                if (argument.Length != 0 && !argument.Equals("plan", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Use /billing or /billing plan. Purchases and plan changes are unavailable.");
                await BillingAsync(host, argument.Length > 0, Current, token);
            }
            if (fromDraft && Current()) await RestoreCommandDraftAsync(chat, command.TrimStart());
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (Current()) chat.Warning = Ui.Error(ex); }
        finally { chat.Submitting = false; }
    }
}
