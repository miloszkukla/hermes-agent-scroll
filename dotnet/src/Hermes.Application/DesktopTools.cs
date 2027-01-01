using System.Text.Json;
using Hermes.Core;

namespace Hermes.Application;

/// <summary>A validated request for the active Avalonia conversation only.</summary>
public sealed record DesktopRequest(string SessionId, string Tool, string Action, string? Path = null,
    string? Accent = null, Appearance? Mode = null, string? Skin = null);

internal static class DesktopTools
{
    internal static readonly ToolDefinition[] Definitions =
    [
        new("focus_pane", "Request a pane in the active desktop chat. This never runs a command. User approval required.",
            """{"type":"object","properties":{"pane":{"type":"string","enum":["chat","files","terminal","review","sessions"]}},"required":["pane"],"additionalProperties":false}"""),
        new("desktop_preview", "Show a project file beside this chat. Supply a relative project path in url for open. Read reports only whether the requested preview is visible. No web URLs, content, other windows or screens. User approval required.",
            """{"type":"object","properties":{"action":{"type":"string","enum":["open","close","read"]},"url":{"type":"string","maxLength":1024}},"required":["action"],"additionalProperties":false}"""),
        new("set_theme", "Propose a desktop accent, skin or appearance mode for the active profile. The user can adjust or decline. Use picker alone to let them choose.",
            """{"type":"object","properties":{"accent":{"type":"string","description":"theme, mono, green, cyan, nous, violet, pink, red, orange or #rrggbb"},"mode":{"type":"string","enum":["dark","light","system"]},"skin":{"type":"string","enum":["nous","nous-alt","github","catppuccin","everforest","solarized","classic","midnight","ember","mono","noir","cyberpunk","slate"]},"picker":{"type":"string","enum":["accent"]}},"additionalProperties":false}""")
    ];

    private static DesktopRequest Parse(ToolCall call, string session, Preferences settings)
    {
        if (call.Arguments.Length > 8192) throw new ArgumentException();
        using var json = JsonDocument.Parse(call.Arguments, new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new ArgumentException();
        string? Value(string name) => root.TryGetProperty(name, out var item) ? item.GetString() : null;
        void RequireFields(params string[] valid)
        {
            foreach (var pair in root.EnumerateObject())
                if (pair.Value.ValueKind != JsonValueKind.String || !valid.Contains(pair.Name))
                    throw new ArgumentException();
        }
        switch (call.Name)
        {
            case "focus_pane":
                RequireFields("pane");
                string? pane = Value("pane");
                if (pane is not ("chat" or "files" or "terminal" or "review" or "sessions") ||
                    pane == "files" && !settings.Allows(Toolset.Files) ||
                    pane is "terminal" or "review" && !settings.Allows(Toolset.Terminal))
                    throw new ArgumentException();
                return new(session, call.Name, pane);
            case "desktop_preview":
                RequireFields("action", "url");
                var action = Value("action");
                string? path = Value("url")?.Replace('\\', '/');
                if (!settings.Allows(Toolset.Files) || action is not ("open" or "close" or "read") ||
                    action == "open" && path == null || path != null &&
                    (path.Length is 0 or > 1024 || path != path.Trim() || path.Contains(':') ||
                     path.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) ||
                     path.Split('/').Any(s => s is "." or ".." or "")))
                    throw new ArgumentException();
                return new(session, call.Name, action, path);
            case "set_theme":
                RequireFields("picker", "accent", "mode", "skin");
                if (Value("picker") != null)
                {
                    if (Value("picker") != "accent" || root.EnumerateObject().Count() != 1) throw new ArgumentException();
                    return new(session, call.Name, "picker");
                }
                var accent = Value("accent");
                var skin = Value("skin");
                Appearance? mode = Value("mode") switch
                {
                    "dark" => Appearance.Dark, "light" => Appearance.Light, "system" => Appearance.System,
                    null => null, _ => throw new ArgumentException()
                };
                if (accent == null && skin == null && mode == null ||
                    accent != null && !Preferences.ValidAccent(accent) ||
                    skin != null && !Preferences.Skins.Contains(skin))
                    throw new ArgumentException();
                return new(session, call.Name, "apply", Accent: accent, Mode: mode, Skin: skin);
            default: throw new ArgumentException();
        }
    }

    internal static async Task<ToolResult> ExecuteAsync(ToolCall call, string session, Preferences settings,
        TurnCallbacks callbacks, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (callbacks.Desktop == null || callbacks.Approve == null)
            return new("Desktop controls are unavailable.", true);
        DesktopRequest request;
        try { request = Parse(call, session, settings); }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return new("Invalid or disabled desktop action. Check the tool parameters.", true);
        }
        string action = request.Tool switch
        {
            "focus_pane" => "Reveal a desktop pane. No commands will run.",
            "desktop_preview" when request.Action == "read" => "Report whether this chat’s file preview is open. No file contents will be sent.",
            "desktop_preview" => "Change the file preview beside this chat. This may collapse split view.",
            _ => "Open Appearance to review a proposed change. Apply to save it to this profile."
        };
        bool allowed = await callbacks.Approve(new(call.Name, action, call.Arguments), token).ConfigureAwait(false);
        if (!allowed) return new("The user declined. Do not retry.", true);
        token.ThrowIfCancellationRequested();
        return await callbacks.Desktop(request, token).ConfigureAwait(false);
    }
}
