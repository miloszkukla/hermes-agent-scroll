using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Hermes.Application;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task DesktopToolControlRequiresASeparateProfileDecisionAndKeepsTheDraft(bool accept) =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            var saved = window.Host.Profile.Load();
            chat.SavedText = "Keep this caption";
            chat.Draft = "/tools disable files terminal";
            chat.Files.Add(DraftImage);
            var pending = window.SendAsync();
            var dialog = await ModalAsync(window);
            Assert.Equal("Save for profile", dialog.Accept.Content);
            var details = Assert.Single(dialog.Form.Children.OfType<SelectableTextBlock>()).Text;
            Assert.Contains("files    enabled → disabled", details);
            Assert.Contains("terminal    enabled → disabled", details);
            Assert.Contains(window.Host.Profile.Name, details);
            Assert.Contains("future turns", details);
            Assert.Equal(saved, window.Host.Profile.Load());
            if (accept) Frame(dialog, "tool-groups-review");
            Click(accept ? dialog.Accept : dialog.Cancel);
            await pending;
            var disabled = accept ? Toolset.Files | Toolset.Terminal : Toolset.None;
            Assert.Equal(saved with { DisabledToolsets = disabled }, window.Host.Profile.Load());
            Assert.Equal(disabled, window.Host.Settings.DisabledToolsets);
            Assert.Contains(accept ? "saved" : "declined", chat.Warning);
            Assert.True(chat.IsNotice);
            Assert.Equal("Keep this caption", chat.Draft);
            Assert.Same(DraftImage, Assert.Single(chat.Files));
            Assert.Empty(window.Host.Store.List());
            Assert.Null(chat.Id);
            chat.Files.Clear();
            chat.Draft = "";
            chat.SavedText = null;
        });

    [AvaloniaTheory]
    [InlineData("profile")]
    [InlineData("draft")]
    [InlineData("pause")]
    public Task DesktopToolControlRechecksProfilePauseAndEditorBeforeSaving(string changed) =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var chat = window.CurrentChat;
            chat.Draft = "/tools disable memory";
            var pending = window.SendAsync();
            var dialog = await ModalAsync(window);
            if (changed == "profile") host.Profile.Save(host.Settings with { Model = "edited-elsewhere" });
            if (changed == "draft") chat.Draft = "New caption";
            if (changed == "pause") host.Pause.Engage();
            Click(dialog.Accept);
            await pending;
            Assert.True(host.Settings.Allows(Toolset.Memory));
            Assert.True(host.Profile.Load().Allows(Toolset.Memory));
            if (changed == "draft") Assert.Equal("New caption", chat.Draft);
            else Assert.True(chat.HasWarning, chat.Warning);
            Assert.Empty(host.Store.List());
            chat.Draft = "";
        });

    [AvaloniaTheory]
    [InlineData("/tools", "clarify")]
    [InlineData("/tools list files", "Read, search")]
    [InlineData("/toolsets", "terminal")]
    [InlineData("/mcp", "No servers started")]
    [InlineData("/reload", "Local inspection only")]
    [InlineData("/reload-mcp", "No servers started")]
    [InlineData("/reload skills", "No guide was activated")]
    public Task DesktopToolControlInspectionRequiresNoModelOrService(string command, string expected) =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            var host = window.Host;
            var before = host.Profile.Load();
            File.WriteAllText(Path.Combine(host.Profile.Home, "mcp.json"),
                """{"enabled":true,"mcp_servers":{"fixture-private-server-name":{"command":"private-program"}}}""");
            chat.Draft = command;
            var pending = window.SendAsync();
            var sheet = await ModalAsync(window);
            var body = Assert.Single(sheet.Form.Children.OfType<SelectableTextBlock>()).Text;
            Assert.Contains(expected, body);
            if (command == "/toolsets") Frame(sheet, "tool-groups");
            Assert.DoesNotContain("private-program", body);
            Assert.DoesNotContain("fixture-private-server-name", body);
            Click(sheet.Cancel);
            await pending;
            Assert.Equal(before, host.Profile.Load());
            Assert.Empty(host.Store.List());
            Assert.Null(chat.Id);
            Assert.Empty(chat.Draft);
        });

    [AvaloniaTheory]
    [InlineData("/q /tools enable files")]
    [InlineData("/s /mcp")]
    [InlineData("/q edit 1 /reload")]
    [InlineData("/tools enable read_file")]
    [InlineData("/tools enable all")]
    [InlineData("/reload mcp always")]
    [InlineData("/mcp add private-program")]
    public Task DesktopToolControlsRejectIndirectAndInvalidChanges(string command) =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            var saved = window.Host.Profile.Load();
            chat.Draft = command;
            await window.SendAsync();
            Assert.True(chat.HasWarning);
            Assert.Equal(command, chat.Draft);
            Assert.Empty(chat.LocalQueue);
            Assert.Equal(saved, window.Host.Profile.Load());
            Assert.Empty(window.Host.Store.List());
            chat.Draft = "";
        });

    [AvaloniaTheory]
    [InlineData("busy")]
    [InlineData("restored")]
    [InlineData("conflict")]
    public Task DesktopToolControlCannotRunFromABusyOrRestoredDraft(string state) =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "/tools disable files";
            chat.Busy = state == "busy";
            chat.DraftConflict = state == "conflict";
            if (state == "restored") chat.SavedText = chat.Draft;
            await window.SendAsync();
            Assert.Contains("idle private chat", chat.Warning);
            Assert.True(window.Host.Profile.Load().Allows(Toolset.Files));
            Assert.Empty(chat.LocalQueue);
            chat.Busy = false;
            chat.DraftConflict = false;
            chat.Draft = "";
            chat.SavedText = null;
        });

    [AvaloniaTheory]
    [InlineData("/tools disable files")]
    [InlineData("/mcp")]
    [InlineData("/reload skills")]
    public Task DesktopToolControlCannotReadOrChangeSettingsFromConnectedChats(string command) =>
        WithGatewayWindowAsync(false, async (window, _, _, _) =>
        {
            var chat = window.CurrentChat;
            var before = window.Host.Profile.Load();
            chat.Draft = command;
            await window.SendAsync();
            Assert.Contains("idle private chat", chat.Warning);
            Assert.Equal(before, window.Host.Profile.Load());
            Assert.Equal(command, chat.Draft);
            Assert.Null(chat.Id);
            chat.Draft = "";
        });

    [AvaloniaFact]
    public Task DesktopToolControlHoldsOlderCommandsAtRetryAndQueueDrain() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var id = host.CreateInteractiveChat().Id;
            const string line = "/tools disable files";
            host.Store.Append(id, new("user", line));
            host.Store.EnqueueInput(id, line, []);
            await window.OpenAsync(id);
            var chat = window.CurrentChat;
            chat.Draft = "/retry";
            await window.SendAsync();
            Assert.Contains("idle private chat", chat.Warning);
            chat.Draft = "/q drain";
            var draining = window.SendAsync();
            var sheet = await ModalAsync(window);
            Assert.Equal("Resume queue", sheet.Accept.Content);
            Click(sheet.Accept);
            await draining.WaitAsync(TimeSpan.FromSeconds(30), Token);
            Assert.Contains("idle private chat", chat.Warning);
            Assert.Equal(line, Assert.Single(host.Store.QueuedInputs(id)).Text);
            Assert.True(host.Profile.Load().Allows(Toolset.Files));
            Assert.Single(host.Store.Messages(id));
            Assert.Null(chat.QueuePermit);
            chat.Draft = "";
        });
}
