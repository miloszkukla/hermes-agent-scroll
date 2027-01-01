using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Desktop.ViewModels;
using Hermes.Desktop.Views;
using Hermes.Tools;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static string HelpText(Sheet sheet)
    {
        Dispatcher.UIThread.RunJobs();
        sheet.UpdateLayout();
        return string.Join("\n", sheet.Form.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
    }

    private static TextBox HelpSearch(Sheet sheet) =>
        Assert.Single(sheet.Form.GetVisualDescendants().OfType<TextBox>());

    [AvaloniaTheory]
    [InlineData("/help /rollback", "/rollback [ID | N]")]
    [InlineData("/? profile", "/settings")]
    [InlineData("/help --KEEP", "/compress")]
    [InlineData("/help /q", "/queue")]
    public Task CommandHelpFiltersWithoutReplacingTheDraftOrSending(string command, string expected) =>
        WithWindowAsync(async (window, provider) =>
        {
            var chat = window.CurrentChat;
            chat.SavedText = "Unsent personal message";
            chat.Draft = command;
            chat.Files.Add(DraftImage);
            var sending = window.SendAsync();
            var sheet = await ModalAsync(window);
            Assert.Equal("Commands and shortcuts · Hermes", sheet.Title);
            Assert.False(sheet.Accept.IsVisible);
            Assert.Contains(expected, HelpText(sheet));
            Assert.DoesNotContain("Unsent personal message", HelpText(sheet));
            var search = HelpSearch(sheet);
            search.Text = "/snapshot";
            Assert.Contains("/backup", HelpText(sheet));
            search.Text = "Keyboard shortcuts";
            Assert.Contains("Ctrl+K", HelpText(sheet));
            Assert.DoesNotContain("/rollback", HelpText(sheet));
            search.Text = "missing-command-name";
            Assert.Contains(CommandHelp.NoResults, HelpText(sheet));
            search.Text = "/worktree";
            sheet.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.Control);
            sheet.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.Control);
            Assert.True(sheet.IsVisible);
            Assert.Contains("locked detached", HelpText(sheet));
            if (command.StartsWith("/help /rollback", StringComparison.Ordinal))
            {
                search.Text = "";
                Assert.Contains("/rollback", HelpText(sheet));
                Frame(sheet, "command-guide");
            }
            Click(sheet.Cancel);
            await sending;
            Assert.Equal("Unsent personal message", chat.Draft);
            Assert.Same(DraftImage, Assert.Single(chat.Files));
            Assert.False(provider.Streaming.Task.IsCompleted);
            Assert.Empty(window.Host.Store.List());
            Assert.Empty(chat.LocalQueue);
            chat.Files.Clear();
            chat.SavedText = null;
            chat.Draft = "";
        });

    [AvaloniaFact]
    public Task CommandHelpShowsOnlyPrivateSkillMetadataAndNeverActivatesGuides() =>
        WithWindowAsync(async (window, provider) =>
        {
            var home = window.Host.Profile.Home;
            void Guide(string name, string description)
            {
                var folder = Directory.CreateDirectory(Path.Combine(home, "skills", name));
                File.WriteAllText(Path.Combine(folder.FullName, "SKILL.md"),
                    SkillCatalog.Template(name, description, "Never show body text."));
            }
            Guide("ferry-check", "Read földer information");
            Guide("snapshot", "Retired guide must stay hidden.");
            Guide("note-secret", "Avoid api_key=synthetic-secret-long-example.");
            var chat = window.CurrentChat;
            chat.Draft = "/help skills";
            var sending = window.SendAsync();
            var sheet = await ModalAsync(window);
            var content = HelpText(sheet);
            Assert.Contains("/ferry-check", content);
            Assert.DoesNotContain("Retired guide", content);
            Assert.DoesNotContain("Never show body", content);
            Assert.DoesNotContain("synthetic-secret", content);
            HelpSearch(sheet).Text = "FÖLDER";
            Assert.Contains("/ferry-check", HelpText(sheet));
            Click(sheet.Cancel);
            await sending;
            Assert.False(File.Exists(Path.Combine(home, "skills", ".usage.json")));
            Assert.False(provider.Streaming.Task.IsCompleted);
            Assert.Empty(window.Host.Store.List());
        });

    [AvaloniaFact]
    public Task CommandHelpConnectedSearchNeverIncludesPrivateShortcutsOrCreatesAnOwnerTurn() =>
        WithGatewayWindowAsync(false, async (window, _, _, provider) =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(window.Host.Profile.Home, "skills", "private-only")).FullName;
            File.WriteAllText(Path.Combine(folder, "SKILL.md"), SkillCatalog.Template("private-only", "Hidden notes", "Hidden guidance."));
            var chat = window.CurrentChat;
            string? before = chat.Id;
            chat.Draft = "/help skills";
            var sending = window.SendAsync();
            var sheet = await ModalAsync(window);
            Assert.Contains(CommandHelp.NoSkills, HelpText(sheet));
            var search = HelpSearch(sheet);
            search.Text = "";
            string overview = HelpText(sheet);
            Assert.Contains("/controls", overview);
            Assert.Contains("/heartbeat", overview);
            Assert.Contains("/loop [status | pause | resume | stop]", overview);
            Assert.DoesNotContain("clear | hold | drain", overview);
            Assert.DoesNotContain("/processes", overview);
            Assert.DoesNotContain("/private-only", overview);
            Assert.DoesNotContain("/mcp", overview);
            Assert.DoesNotContain("/billing", overview);
            Assert.DoesNotContain("/skills", overview);
            Click(sheet.Cancel);
            await sending;
            Assert.Equal(before, chat.Id);
            Assert.False(provider.Streaming.Task.IsCompleted);
            Assert.Empty(chat.Items);
        });

    [AvaloniaTheory]
    [InlineData("idle")]
    [InlineData("active")]
    [InlineData("review")]
    public Task CommandHelpFromMenuLeavesAnUnrelatedDraftUntouched(string scope) =>
        WithWindowAsync(async (window, provider) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "Do not replace this draft.";
            chat.Busy = scope == "active";
            chat.NeedsProviderReview = scope == "review";
            window.KeyPressQwerty(PhysicalKey.K, RawInputModifiers.Control);
            window.KeyReleaseQwerty(PhysicalKey.K, RawInputModifiers.Control);
            var picker = await ModalAsync(window);
            var list = Assert.Single(picker.Form.Children.OfType<ListBox>());
            list.SelectedItem = "Browse slash commands";
            Assert.Equal("Browse slash commands", list.SelectedItem);
            Click(picker.Accept);
            var guide = await ModalAsync(window);
            string text = HelpText(guide);
            Assert.Contains("Ctrl+K", text);
            Assert.Equal(scope == "idle", text.Contains("/rollback", StringComparison.Ordinal));
            Assert.DoesNotContain(chat.Draft, text);
            Click(guide.Cancel);
            Assert.Equal("Do not replace this draft.", chat.Draft);
            Assert.False(provider.Streaming.Task.IsCompleted);
            Assert.Empty(chat.LocalQueue);
            chat.Busy = chat.NeedsProviderReview = false;
            chat.Draft = "";
        });

    [AvaloniaTheory]
    [InlineData("/commands do-not-echo", "/help")]
    [InlineData("/snapshot do-not-echo", "/backup")]
    [InlineData("/generate_pet do-not-echo", "unavailable")]
    [InlineData("/heartbeat do-not-echo", "/loop")]
    [InlineData("/queue edit 1 /help do-not-echo", "idle chat")]
    [InlineData("/s /help do-not-echo", "idle chat")]
    [InlineData("/help command\ndo-not-echo", "single search phrase")]
    public Task CommandHelpRefusesRetiredAndUnsafeInputs(string text, string expected) =>
        WithWindowAsync(async (window, provider) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = text;
            await window.SendAsync();
            Assert.Contains(expected, chat.Warning);
            Assert.DoesNotContain("do-not-echo", chat.Warning);
            Assert.Equal(text, chat.Draft);
            Assert.Empty(window.Host.Store.List());
            Assert.Empty(chat.LocalQueue);
            Assert.False(provider.Streaming.Task.IsCompleted);
            chat.Draft = "";
        });

    [AvaloniaFact]
    public Task CommandHelpBlocksBusyInputAndKeepsHistorySeparate() =>
        WithWindowAsync(async (window, provider) =>
        {
            var chat = window.CurrentChat;
            chat.Busy = true;
            chat.Draft = "/help /queue";
            await window.SendAsync();
            Assert.Contains("idle chat", chat.Warning);
            Assert.Equal("/help /queue", chat.Draft);
            Assert.Empty(chat.LocalQueue);
            Assert.False(provider.Streaming.Task.IsCompleted);
            chat.Draft = "";
            chat.Busy = false;
            var archived = new ChatViewModel { Archived = true };
            Assert.All(DesktopGuide.BuiltIns(archived, HelpSurface.History),
                row => Assert.Equal(DesktopGuide.Keyboard, row.Group));
            var group = new ChatViewModel { RoomId = "room", Remote = true };
            Assert.DoesNotContain(DesktopGuide.BuiltIns(group, HelpSurface.Group),
                row => row.Name is "/steer" or "/queue" or "/skills" or "/heartbeat");
        });
}
