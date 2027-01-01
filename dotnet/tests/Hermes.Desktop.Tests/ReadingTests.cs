using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Core;
using Hermes.Desktop.Views;
using Hermes.Web;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [Fact]
    public void SavedSourcesHandleOnlyVisibleSuccessfulWebReceiptsWithSafeUrls()
    {
        const string page = """{"url":"https://example.test/a","title":"Heading","snapshot":"Report text"}""";
        const string malformed = """{"results":[{"url":"file:///home/a","content":"private"},{"url":"https://bob@sample.com/","content":"credentials"},false,null]}""";
        var entries = SavedSource.Collect([
            new("tool", page, ToolName: "browser_scroll"), new("tool", page, ToolName: "browser_navigate"),
            new("tool", malformed, ToolName: "web_extract"),
            new("tool", """{"data":{"web":[{"url":"https://example.test/b","title":"Hit","description":"An excerpt"}]}}""", ToolName: "web_search"),
            new("tool", """{"url":"https://example.test/c","snapshot":"bad"}""", ToolName: "browser_snapshot", IsError: true),
            new("tool", """{"url":"https://example.test/d","snapshot":"bad"}""", ToolName: "terminal"),
            new("tool", "{", ToolName: "web_search")
        ]);
        Assert.Equal(["Report text", "An excerpt"], entries.Select(e => e.Content));
    }

    [AvaloniaFact]
    public Task WebResultsCanBeReadOfflineBeforeConfirmingAnExternalLink() => WithWindowAsync(async (window, _) =>
    {
        window.CurrentChat.Commit(new ChatMessage("tool", """
            {"results":[{"url":"https://docs.example.test/build","title":"Project handbook","content":"Compile the release binaries on the target platform."}]}
            """, ToolName: "web_extract"));
        await window.SourcesAsync();
        var panel = window.Inspector;
        window.UpdateLayout();
        var title = panel.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Project handbook");
        Click(title.GetVisualAncestors().OfType<Button>().First());
        Frame(window, "web-sources");
        Assert.Contains(panel.GetVisualDescendants().OfType<SelectableTextBlock>(), t => t.Text?.Contains("release binaries") == true);
        Click(panel.GetVisualDescendants().OfType<Button>().Single(b => b.Content is "Review link"));
        var check = await ModalAsync(window);
        Assert.Contains(check.Form.Children.OfType<SelectableTextBlock>(), t => t.Text == "https://docs.example.test/build");
        Click(check.Cancel);
        Assert.Empty(window.Host.Store.List());
    });

    [AvaloniaFact]
    public Task ReadingViewsOmitActiveHtmlAndRetainTheOriginalSource() => WithWindowAsync(async (window, _) =>
    {
        const string html = """
            <main><h1>Port report</h1><p>Build succeeded.</p><img src="https://invalid.example/hidden" alt="test graph">
            <script>no_execution()</script><iframe src="https://invalid.example/signin">leak</iframe>
            <form>ignored</form><div hidden>private text</div></main>
            """;
        var text = await PageText.PreviewHtmlAsync(html, Token);
        Assert.Contains("# Port report", text);
        Assert.DoesNotContain("invalid.example", text);
        Assert.DoesNotContain("no_execution", text);
        Assert.DoesNotContain("private text", text);
        Assert.DoesNotContain("ignored", text);
        Assert.DoesNotContain("leak", text);
        window.CurrentChat.Commit(new ChatMessage("assistant", "~~~html\n" + html + "\n~~~"));
        await window.ArtifactsAsync();
        var panel = window.Inspector;
        window.UpdateLayout();
        Click(panel.GetVisualDescendants().OfType<Button>().Single(b => b.Content is "Reading view"));
        await UntilAsync(() => panel.GetVisualDescendants().OfType<MarkdownView>().Any(), "Artifact preview failed.");
        Assert.Empty(panel.GetVisualDescendants().OfType<Image>());
        Assert.Contains(panel.GetVisualDescendants().OfType<MarkdownView>(), md => md.Markdown?.Contains("Build succeeded") == true);
        Click(panel.GetVisualDescendants().OfType<Button>().Single(b => b.Content is "Back"));
        Assert.Contains(panel.GetVisualDescendants().OfType<Button>(), b => b.Content is "Reading view");
        Assert.Contains("no_execution", window.CurrentChat.Items.Single().Text);
    });

    [AvaloniaFact]
    public Task ProjectMarkdownAndAttachmentUseOnlyTheDisplayedExcerpt() => WithWindowAsync(async (window, _) =>
    {
        const string text = "# Read this\nA | B\n123|keep this\n";
        var path = Path.Combine(window.CurrentChat.Workspace!, "guide.md");
        File.WriteAllText(path, text);
        await window.ProjectFilesAsync();
        var panel = window.Inspector;
        await UntilAsync(() => panel.GetVisualDescendants().OfType<Button>()
            .Any(b => b.Content is TextBlock { Text: "guide.md" }), "The guide was missing from the project file list.");
        Click(panel.GetVisualDescendants().OfType<Button>().Single(b => b.Content is TextBlock { Text: "guide.md" }));
        await UntilAsync(() => panel.GetVisualDescendants().OfType<Button>().Any(b => b.Content is "Reading view"), "Missing reading view.");
        Click(panel.GetVisualDescendants().OfType<Button>().Single(b => b.Content is "Reading view"));
        Assert.Equal(text, panel.GetVisualDescendants().OfType<MarkdownView>().Single().Markdown);
        Click(panel.GetVisualDescendants().OfType<Button>().Single(b => b.Content is "Back"));
        await UntilAsync(() => panel.GetVisualDescendants().OfType<Button>().Any(b => b.Content is "Attach excerpt"), "Missing attach button.");
        Click(panel.GetVisualDescendants().OfType<Button>().Single(b => b.Content is "Attach excerpt"));
        var file = Assert.Single(window.CurrentChat.Files);
        Assert.Equal("guide.excerpt.md", file.Name);
        Assert.Equal(text, Encoding.UTF8.GetString(Convert.FromBase64String(file.DataBase64)));
        Assert.Empty(window.Host.Store.List());
    }, host => host.Configure(host.Settings with
    {
        Workspace = Directory.CreateDirectory(Path.Combine(host.Profile.Root, "docs")).FullName
    }));
}
