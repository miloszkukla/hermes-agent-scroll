using Hermes.Application;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private const string NavigationHint = "Use this command directly in an idle chat. Nothing was queued or sent.";

    private static bool NavigationCommand(ReadOnlySpan<char> line) =>
        GuideControl(line) ||
        Matches(line, "/version") || Matches(line, "/v") || Matches(line, "/debug") || Matches(line, "/palette") ||
        Matches(line, "/verbose") || Matches(line, "/focus") ||
        Matches(line, "/ts") || Matches(line, "/timestamps") || Matches(line, "/sb") || Matches(line, "/statusbar");

    private Task ShowVersionAsync() => ShowTextAsync("About Hermes", HermesDiagnostics.VersionDetails);

    private Task ShowDiagnosticsAsync() => ShowTextAsync("Local diagnostics",
        HermesDiagnostics.Summary(_current.Remote || _gateway != null ? null : _host.Settings));

    private async Task NavigationAsync(ChatViewModel chat, string text)
    {
        if (chat.Busy || chat.Submitting || chat.DraftConflict)
        {
            chat.Warning = NavigationHint;
            return;
        }
        if (GuideControl(text) && !Matches(text, "/focus"))
        {
            await GuideCommandAsync(chat, text, fromDraft: true);
            return;
        }
        var parts = text.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string name = parts[0].ToLowerInvariant();
        string? argument = parts.ElementAtOrDefault(1);
        if (name == "/focus")
        {
            chat.Warning = "Use /verbose focus [on|off|status] instead of /focus.";
            return;
        }
        if (name == "/verbose")
        {
            await ChangeProgressAsync(chat, argument ?? "", text);
            return;
        }
        if (name is "/ts" or "/timestamps" or "/sb" or "/statusbar")
        {
            await DisplayAsync(chat, name is "/ts" or "/timestamps", argument, text);
            return;
        }
        if (argument != null && name != "/palette")
        {
            chat.Warning = "Use /version or /debug without arguments. Upload is unavailable.";
            return;
        }
        if (name == "/palette" && (argument is { Length: > 128 } || text.Any(char.IsControl)))
        {
            chat.Warning = "Enter a single search phrase of up to 128 characters.";
            return;
        }
        var host = _host;
        chat.Warning = null;
        await RestoreCommandDraftAsync(chat, text);
        if (_current != chat || _host != host || _closing) return;
        if (name == "/palette") await CommandCenterAsync(argument);
        else if (name == "/debug") await ShowDiagnosticsAsync();
        else await ShowVersionAsync();
    }
}
