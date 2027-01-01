using Hermes.Application;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private ToolProgressDisplay _toolProgress = new();

    private void ApplyDisplay(bool timestamps, bool usage)
    {
        PrimaryPane.ShowTimestamps = timestamps;
        if (_rightPane != null) _rightPane.ShowTimestamps = timestamps;
        UsageButton.IsVisible = ContextButton.IsVisible = usage;
    }

    private string? LoadPrivateDisplay()
    {
        string? readingError = LoadReading();
        try
        {
            var display = DisplayPreferences.Read(_host.Profile);
            _toolProgress = new(Focus: display.FocusView);
            ApplyDisplay(display.Timestamps ?? true, true);
            return readingError;
        }
        catch (Exception ex)
        {
            _toolProgress = new();
            ApplyDisplay(true, true);
            return "Using default display settings. " + Ui.Error(ex);
        }
    }

    private async Task ChangeProgressAsync(ChatViewModel chat, string argument, string? command = null)
    {
        var host = _host;
        if (!CanManageProfile(chat, host) || chat.Submitting || chat.DraftConflict || chat.WorkingElsewhere)
        {
            chat.Warning = "Use /verbose directly in an idle private chat. Nothing was sent or changed.";
            return;
        }
        try
        {
            if (command?.Any(char.IsControl) == true) throw new ArgumentException(ToolProgressDisplay.Usage);
            var (display, message) = _toolProgress.Choose(argument);
            if (command != null) await RestoreCommandDraftAsync(chat, command);
            if (!CanManageProfile(chat, host) || chat.Submitting || chat.DraftConflict) return;
            if (display.Focus != _toolProgress.Focus)
                DisplayPreferences.SetFocus(host.Profile, display.Focus);
            _toolProgress = display;
            foreach (var open in DraftChats())
                if (!open.Busy) open.SetProgress(display);
            chat.ShowNotice(message);
        }
        catch (ArgumentException) { chat.Warning = ToolProgressDisplay.Usage; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            chat.Warning = "Focus unchanged. Check this profile’s display.json and try again.";
        }
    }

    private async Task DisplayAsync(ChatViewModel chat, bool times, string? action = null, string? command = null)
    {
        if (chat.Busy || chat.Submitting || chat.DraftConflict)
        {
            chat.Warning = NavigationHint;
            return;
        }
        action = action?.ToLowerInvariant();
        if (action is not (null or "on" or "off" or "status") || command?.Any(char.IsControl) == true)
        {
            chat.Warning = times ? "Use /ts on, /ts off or /ts status." :
                "Use /sb on, /sb off or /sb status. Battery and busy marks are terminal options.";
            return;
        }
        var host = _host;
        var gateway = _gateway;
        if (command != null) await RestoreCommandDraftAsync(chat, command);
        if (_current != chat || _host != host || _gateway != gateway || _closing) return;
        bool current = times ? PrimaryPane.ShowTimestamps : UsageButton.IsVisible;
        bool enabled = action switch { "on" => true, "off" => false, "status" => current, _ => !current };
        bool persist = times && !chat.Remote && gateway == null;
        if (action != "status")
        {
            if (persist)
            {
                try { DisplayPreferences.SetTimestamps(host.Profile, enabled); }
                catch (Exception ex)
                {
                    chat.Warning = "Could not save message times. " + Ui.Error(ex);
                    return;
                }
            }
            ApplyDisplay(times ? enabled : PrimaryPane.ShowTimestamps, times ? UsageButton.IsVisible : enabled);
        }
        string state = enabled ? "on" : "off";
        chat.ShowNotice(times ? $"Message times are {state}." + (persist ? "" : " Applies to this connection only.") :
            $"Usage and context are {state} in this window. Status messages and service controls stay visible.");
    }
}
