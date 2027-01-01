using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Desktop.Views;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static async Task<Sheet> RecoverySheetAsync(MainWindow window, string name)
    {
        await UntilAsync(() => window.OwnedWindows.OfType<Sheet>()
            .Any(s => s.IsVisible && s.Title == name + " · Hermes") || window.CurrentChat.HasWarning,
            $"The {name} window did not appear.");
        Assert.False(window.CurrentChat.HasWarning, window.CurrentChat.Warning);
        return Assert.Single(window.OwnedWindows.OfType<Sheet>(), s => s.IsVisible && s.Title == name + " · Hermes");
    }

    private static async Task<string> MakeCheckpointAsync(MainWindow window, FixtureProvider provider)
    {
        var path = Path.Combine(window.CurrentChat.Workspace!, "plan.md");
        File.WriteAllText(path, "First line\nRelease candidate\nPrivate note 738\n");
        await ApprovedCallAsync(window, provider, "patch",
            """{"path":"plan.md","old_string":"Release candidate","new_string":"Final release"}""");
        Assert.Contains("Final release", File.ReadAllText(path));
        Assert.Single(window.Host.FileHistory(window.CurrentChat.Id!));
        window.CurrentChat.Warning = null;
        return path;
    }

    [AvaloniaTheory]
    [InlineData("decline")]
    [InlineData("changed")]
    [InlineData("pause")]
    [InlineData("accept")]
    public Task DesktopRetainedVersionsRequireApprovalForOneExactCheckpoint(string outcome) =>
        WithWindowAsync(async (window, provider) =>
        {
            string path = await MakeCheckpointAsync(window, provider);
            var chat = window.CurrentChat;
            var host = window.Host;
            chat.Draft = "Continue with the tests";
            string id = chat.Id!;
            var messages = host.Store.Messages(id).Select(m => m.Sequence).ToArray();
            var opening = window.FileHistoryAsync();
            var list = await RecoverySheetAsync(window, "File history");
            Click(ButtonNamed(list, "Keep…"));
            var review = await RecoverySheetAsync(window, "Keep an earlier version");
            var editor = Assert.Single(review.Form.Children.OfType<TextBox>());
            Assert.True(editor.IsReadOnly);
            Assert.Contains("plan.md", editor.Text);
            Assert.Contains("plaintext copy", editor.Text);
            Assert.Contains("Release candidate", editor.Text);
            Assert.DoesNotContain("Final release", editor.Text);
            if (outcome == "accept") Frame(review, "retained-review");
            if (outcome == "changed") chat.Draft = "Do something else";
            if (outcome == "pause") host.Pause.Engage("synthetic pause");
            Click(outcome == "decline" ? review.Cancel : review.Accept);
            await opening.WaitAsync(Token);
            if (outcome == "pause") host.Pause.Resume();
            if (outcome == "accept") Assert.Single(host.RetainedVersions(id));
            else Assert.Empty(host.RetainedVersions(id));
            Assert.Equal(outcome == "changed" ? "Do something else" : "Continue with the tests", chat.Draft);
            Assert.Equal(messages, host.Store.Messages(id).Select(m => m.Sequence));
            Assert.Contains("Final release", File.ReadAllText(path));
        }, ConfigureProject);

    [AvaloniaFact]
    public Task DesktopRetainedVersionsReopenCompareAndCopyWithoutLiveTools() =>
        WithWindowAsync(async (source, provider) =>
        {
            string path = await MakeCheckpointAsync(source, provider);
            string id = source.CurrentChat.Id!;
            var change = Assert.Single(source.Host.FileHistory(id));
            var before = source.Host.Store.Messages(id).Select(m => (m.Sequence, m.Role, m.Content)).ToArray();
            source.CurrentChat.Draft = $"/retain-version {change.CheckpointId} plan.md";
            var keep = source.SendAsync();
            Click((await RecoverySheetAsync(source, "Keep an earlier version")).Accept);
            await keep.WaitAsync(Token);
            var saved = Assert.Single(source.Host.RetainedVersions(id));
            var host = new AgentHost(new Profile(source.Host.Profile.Root), _ => provider);
            var window = new MainWindow(host, new DesktopLaunch(Session: id));
            try
            {
                window.Show();
                await UntilAsync(() => window.CurrentChat.Id == id && !string.IsNullOrEmpty(window.ChatCount.Text),
                    "The chat did not reopen.");
                var chat = window.CurrentChat;
                Assert.Empty(host.FileHistory(id));
                Assert.Equal(saved, Assert.Single(host.RetainedVersions(id)));
                string copy = Path.ChangeExtension(path, "previous.md");
                foreach (var accept in new[] { false, true })
                {
                    chat.Draft = "/retained";
                    var open = window.SendAsync();
                    var list = await RecoverySheetAsync(window, "Retained versions");
                    Assert.True(VisibleLabel(list, "plan.md"));
                    Assert.False(VisibleLabel(list, "Private note 738"));
                    if (accept) Frame(list, "retained-versions");
                    Click(ButtonNamed(list, "Compare"));
                    var details = await RecoverySheetAsync(window, "Retained file");
                    var diff = Assert.Single(details.Form.GetVisualDescendants().OfType<SelectableTextBlock>());
                    Assert.Contains("-Release candidate", diff.Text);
                    Assert.Contains("+Final release", diff.Text);
                    if (accept) Frame(details, "retained-compare");
                    Click(details.Accept);
                    var review = await RecoverySheetAsync(window, "Review a new file");
                    Assert.False(File.Exists(copy));
                    var preview = Assert.Single(review.Form.Children.OfType<TextBox>()).Text;
                    Assert.Contains("plan.previous.md", preview);
                    Assert.Contains("Release candidate", preview);
                    Assert.Contains(saved.Id, preview);
                    Click(accept ? review.Accept : review.Cancel);
                    await open.WaitAsync(Token);
                    Assert.Equal(accept, File.Exists(copy));
                    Assert.Contains("Final release", File.ReadAllText(path));
                }
                Assert.Equal("First line\nRelease candidate\nPrivate note 738\n", File.ReadAllText(copy));
                foreach (var accept in new[] { false, true })
                {
                    chat.Draft = "/retained";
                    var open = window.SendAsync();
                    var list = await RecoverySheetAsync(window, "Retained versions");
                    Click(ButtonNamed(list, "Forget…"));
                    var review = await RecoverySheetAsync(window, "Forget an earlier version");
                    var preview = Assert.Single(review.Form.Children.OfType<TextBox>()).Text;
                    Assert.Contains(saved.Id, preview);
                    Assert.DoesNotContain("Private note 738", preview);
                    Click(accept ? review.Accept : review.Cancel);
                    await open.WaitAsync(Token);
                    Assert.Equal(accept ? 0 : 1, host.RetainedVersions(id).Count);
                }
                Assert.True(File.Exists(copy));
                Assert.Contains("Final release", File.ReadAllText(path));
                Assert.Single(host.Store.Messages(id), m => m.Role == "user");
                Assert.Equal(before, host.Store.Messages(id).Select(m => (m.Sequence, m.Role, m.Content)));
            }
            finally
            {
                window.Close();
                await UntilAsync(() => !window.IsVisible, "Recovery window remained open.");
            }
        }, ConfigureProject);

    [AvaloniaTheory]
    [InlineData("/q /retained")]
    [InlineData("/s /forget-retained abc")]
    [InlineData("/q edit 1 /save-retained abc --as note.md")]
    [InlineData("/retain-version short file.md")]
    [InlineData("/compare-retained 0000")]
    public Task DesktopRetainedVersionsRefuseIndirectOrInvalidCommands(string input) =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = input;
            await window.SendAsync();
            Assert.True(chat.HasWarning);
            Assert.Equal(input, chat.Draft);
            Assert.Empty(chat.LocalQueue);
            Assert.Empty(window.OwnedWindows);
            Assert.Empty(window.Host.Store.List());
        }, ConfigureProject);
}
