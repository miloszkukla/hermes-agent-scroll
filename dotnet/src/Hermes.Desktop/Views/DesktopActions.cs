using System.Text.Json;
using Avalonia.Styling;
using Hermes.Application;
using Hermes.Core;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    internal async Task<ToolResult> ApplyDesktopRequestAsync(ChatViewModel chat, DesktopRequest request, CancellationToken token)
    {
        bool Active() => !_closing && _current == chat && !chat.Remote && chat.Id == request.SessionId &&
            !chat.Archived && !_settingsOpen && _host.Settings.Access == AccessMode.Ask &&
            _host.Settings.Allows(Toolset.Desktop);
        static ToolResult No(string reason) => new(reason, true);
        static ToolResult Yes(object result) => new(JsonSerializer.Serialize(result));

        token.ThrowIfCancellationRequested();
        if (!Active()) return No("This request is only available to the active chat.");
        try
        {
            if (request.Tool == "set_theme")
            {
                if (_desktopApi?.IsRunning == true) return No("Stop the local API before changing appearance.");
                var before = _host.Settings;
                var proposed = before with
                {
                    Skin = request.Skin ?? before.Skin, Theme = request.Mode ?? before.Theme,
                    Accent = request.Accent ?? before.Accent
                };
                proposed.Validate();
                Preferences? applied = null;
                try
                {
                    await PickAppearanceAsync(this, proposed, value =>
                    {
                        token.ThrowIfCancellationRequested();
                        if (!Active()) throw new InvalidOperationException("This chat is no longer active.");
                        _host.Configure(value);
                        applied = value;
                    }, token);
                }
                finally { ApplyLook(_host.Settings); }
                token.ThrowIfCancellationRequested();
                if (applied == null) return No("Appearance unchanged. The user cancelled.");
                return Yes(new
                {
                    success = true, skin = applied.Skin, accent = applied.Accent,
                    mode = applied.Theme.ToString().ToLowerInvariant(),
                    displayed = ActualThemeVariant == ThemeVariant.Light ? "light" : "dark"
                });
            }

            // A pane request must never stop an operator command or discard its unsent input.
            if (_inspector is "Run a command" or "Git changes" && request.Action != "chat")
                return No("Close the current terminal or Git panel before switching panes.");

            if (request.Tool == "focus_pane")
            {
                switch (request.Action)
                {
                    case "chat": Chat.Composer.Focus(); break;
                    case "sessions":
                        if (!Sidebar.IsVisible) ToggleSidebar(null, new());
                        break;
                    case "files" when chat.Workspace != null && _host.Settings.Allows(Toolset.Files):
                        if (_inspector != "Project files") await ProjectFilesAsync();
                        break;
                    case "terminal" when chat.Workspace != null && _host.Settings.Allows(Toolset.Terminal):
                        await ShellAsync();
                        break;
                    case "review" when chat.Workspace != null && _host.Settings.Allows(Toolset.Files):
                        await ShowChangesAsync(read: false);
                        break;
                    default: return No("This pane requires an enabled toolset and an existing project.");
                }
                return Active() ? Yes(new { success = true, pane = request.Action }) : No("The selected conversation changed.");
            }

            if (request.Tool != "desktop_preview" || chat.Workspace == null || !_host.Settings.Allows(Toolset.Files))
                return No("Select a local project with file access before opening a preview.");
            bool Match() => _inspector == "Project files" && _previewPath != null &&
                (request.Path == null || _previewPath.Replace('\\', '/') == request.Path);
            switch (request.Action)
            {
                case "open" when request.Path != null:
                    if (_inspector == "Project files") HideInspector();
                    await ProjectFilesAsync(request.Path);
                    if (!Active() || !Match()) return No("This project file could not be previewed.");
                    return Yes(new { success = true, open = true });
                case "read":
                    return Yes(new { success = true, open = Match() });
                case "close" when Match():
                    HideInspector();
                    return Yes(new { success = true, open = false });
                default: return No("No matching file preview.");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (chat == _current) chat.Warning = Ui.Error(ex);
            return No("The desktop could not complete this action.");
        }
    }
}
