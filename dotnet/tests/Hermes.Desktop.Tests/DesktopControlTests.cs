using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Core;
using Hermes.Desktop.Views;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static void ConfigureProject(AgentHost host) => host.Configure(host.Settings with
    {
        Workspace = Directory.CreateDirectory(Path.Combine(host.Profile.Root, "project")).FullName
    });

    private static async Task ApprovedCallAsync(MainWindow window, FixtureProvider provider, string name, string arguments)
    {
        window.CurrentChat.Draft = "Try " + name;
        provider.NextAction = new(Guid.NewGuid().ToString("N"), name, arguments);
        var sending = window.SendAsync();
        var approval = await ModalAsync(window);
        Assert.Equal("Allow once", approval.Accept.Content);
        Click(approval.Accept);
        await sending.WaitAsync(TimeSpan.FromSeconds(25), Token);
    }

    [AvaloniaFact]
    public Task DesktopActionsRemainInTheActiveChatWithoutExecutingCommandsOrDisclosingPreviews() =>
        WithWindowAsync(async (window, provider) =>
        {
            var chat = window.CurrentChat;
            string project = chat.Workspace!;
            File.WriteAllText(Path.Combine(project, "guide.md"), "Private project note");
            await ApprovedCallAsync(window, provider, "desktop_preview", """{"action":"open","url":"guide.md"}""");
            Assert.True(window.Inspector.IsVisible);
            window.UpdateLayout();
            Assert.Contains(window.Inspector.GetVisualDescendants().OfType<SelectableTextBlock>(), t => t.Text?.Contains("Private project note") == true);
            await ApprovedCallAsync(window, provider, "desktop_preview", """{"action":"read"}""");
            Assert.Contains("\"open\":true", chat.Items.Last(i => i.IsTool).Text);
            Assert.DoesNotContain("Private project note", string.Join(" ", window.Host.Store.Messages(chat.Id!).Select(m => m.Content)));
            await ApprovedCallAsync(window, provider, "desktop_preview", """{"action":"close"}""");
            Assert.False(window.Inspector.IsVisible);
            await ApprovedCallAsync(window, provider, "focus_pane", """{"pane":"review"}""");
            window.UpdateLayout();
            Assert.Contains(window.Inspector.GetVisualDescendants().OfType<Button>(), b => b.Content?.ToString() == "View changes");
            Assert.Empty(window.OwnedWindows);
            await window.FreshAsync();
            var missed = await window.ApplyDesktopRequestAsync(chat, new(chat.Id!, "focus_pane", "files"), Token);
            Assert.True(missed.IsError);
            Assert.False(window.Inspector.IsVisible);
        }, ConfigureProject);

    [AvaloniaFact]
    public Task DesktopActionsThemeProposalRequiresOperatorApplyAndSupportsCancellation() =>
        WithWindowAsync(async (window, provider) =>
        {
            foreach (bool accept in new[] { false, true })
            {
                provider.NextAction = new("theme", "set_theme", """{"skin":"github","mode":"dark","accent":"orange"}""");
                window.CurrentChat.Draft = "Change the theme";
                var sending = window.SendAsync();
                Click((await ModalAsync(window)).Accept);
                await UntilAsync(() => window.OwnedWindows.OfType<Sheet>().Any(s => s.Title == "Appearance · Hermes"),
                    "No appearance review was offered.");
                var editor = await ModalAsync(window);
                Assert.Equal(Color.Parse("#0D1117"), ReadColor("Canvas"));
                Assert.Equal("nous", window.Host.Settings.Skin);
                Click(accept ? editor.Accept : editor.Cancel);
                await sending.WaitAsync(TimeSpan.FromSeconds(25), Token);
                Assert.Equal(accept ? "github" : "nous", window.Host.Profile.Load().Skin);
                Assert.Equal(accept ? "orange" : "theme", window.Host.Profile.Load().Accent);
                Assert.Equal(!accept, window.CurrentChat.Items.Last(i => i.IsTool).IsError);
            }
        });

    [AvaloniaFact]
    public Task FileHistoryReviewsDiffAndCopiesOnlyAfterApproval() => WithWindowAsync(async (window, provider) =>
    {
        var chat = window.CurrentChat;
        string original = Path.Combine(chat.Workspace!, "plan.md");
        string copy = Path.Combine(chat.Workspace!, "plan.previous.md");
        File.WriteAllText(original, "First line\nRelease candidate\nLast line\n");
        await ApprovedCallAsync(window, provider, "patch",
            """{"path":"plan.md","old_string":"Release candidate","new_string":"Final release"}""");
        Assert.Contains("Final release", File.ReadAllText(original));
        Assert.Single(window.Host.FileHistory(chat.Id!));
        foreach (bool accept in new[] { false, true })
        {
            var review = window.FileHistoryAsync();
            var list = await ModalAsync(window);
            Click(ButtonNamed(list, "Compare"));
            var details = await ChildEditorAsync(list, "File version");
            Frame(details, "file-history");
            var code = Assert.Single(details.Form.GetVisualDescendants().OfType<SelectableTextBlock>());
            Assert.Contains("-Release candidate", code.Text);
            Assert.Contains("+Final release", code.Text);
            var view = details.Form.GetVisualDescendants().OfType<ComboBox>().Single();
            view.SelectedIndex = 1;
            Assert.Contains("Release candidate", code.Text);
            Assert.DoesNotContain("Final release", code.Text);
            Click(details.Accept);
            await UntilAsync(() => !list.IsVisible, "The file list did not close.");
            var approval = await ModalAsync(window);
            Assert.False(File.Exists(copy));
            Assert.Contains("plan.previous.md", approval.Form.GetVisualDescendants().OfType<SelectableTextBlock>().Single().Text);
            Click(accept ? approval.Accept : approval.Cancel);
            await review;
            Assert.Equal(accept, File.Exists(copy));
        }
        Assert.Equal("First line\nRelease candidate\nLast line\n", File.ReadAllText(copy));
        Assert.Equal("First line\nFinal release\nLast line\n", File.ReadAllText(original));
        Assert.Equal(2, window.Host.Checkpoints(chat.Id!).Count);
    }, ConfigureProject);

    [AvaloniaFact]
    public Task ContextWindowAndInsightsStayLocalAndExcludeUnsentDrafts() => WithWindowAsync(async (window, _) =>
    {
        window.CurrentChat.Draft = "Unsent planning details";
        var reading = window.ContextWindowAsync();
        var empty = await ModalAsync(window);
        Frame(empty, "context-fresh");
        Assert.Empty(window.Host.Store.List());
        Assert.DoesNotContain(empty.Form.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("Unsent planning") == true);
        Click(empty.Cancel);
        await reading;
        await window.SendAsync();
        var report = window.Host.ContextBreakdown(window.CurrentChat.Id!, Token, canUseDesktop: true);
        var context = window.ContextWindowAsync();
        var sheet = await ModalAsync(window);
        Frame(sheet, "context-window");
        Assert.Contains(sheet.Form.GetVisualDescendants().OfType<TextBlock>(), t =>
            t.Text == $"{report.ContextUsed:N0} of {report.ContextMax:N0} tokens");
        Assert.Contains(sheet.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Conversation");
        Assert.DoesNotContain(sheet.Form.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("Unsent planning") == true);
        Click(sheet.Cancel);
        await context;
        var insights = window.InsightsAsync("14");
        var profile = await ModalAsync(window);
        Frame(profile, "insights");
        Assert.Equal("Last 14 days", profile.GetVisualDescendants().OfType<ComboBox>().Single().SelectedItem);
        Assert.Contains(profile.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("1 metered request") == true);
        Click(profile.Cancel);
        await insights;
        Assert.Single(window.Host.Store.List());
        Assert.Equal(1, window.Host.Store.Usage().Requests);
        await Assert.ThrowsAsync<ArgumentException>(() => window.InsightsAsync("5000"));
    });

    [AvaloniaFact]
    public Task PreviewCompressionLeavesSessionAndChargesAlone() => WithWindowAsync(async (window, _) =>
    {
        var id = window.Host.CreateChat("History").Id;
        var messages = Enumerable.Range(1, 50).SelectMany(i => new[]
        {
            new ChatMessage("user", new string('a', 450) + i),
            new ChatMessage("assistant", new string('b', 500) + i)
        }).ToArray();
        window.Host.Store.AppendBatch(id, messages);
        await window.OpenAsync(id);
        window.CurrentChat.Draft = "/compress --preview --keep 3";
        var sending = window.SendAsync();
        var sheet = await ModalAsync(window);
        Assert.Equal("Compression preview · Hermes", sheet.Title);
        Click(sheet.Cancel);
        await sending;
        Assert.Equal(messages.Length, window.Host.Store.ActiveMessages(id).Count);
        Assert.Equal(0, window.Host.Store.Usage().Requests);
    });
}
