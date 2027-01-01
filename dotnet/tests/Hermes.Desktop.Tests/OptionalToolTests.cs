using System.Net;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Desktop.Views;
using Hermes.SkillHub;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private sealed class CatalogSource : HttpMessageHandler
    {
        public int Calls;
        public const string Guide = "---\nname: one-three-one-rule\ndescription: Help choose an option.\n---\nDescribe one decision.\n";
        public const string Revision = "a22d7fa28ed23dce1f6b732fabf23dbbeacb45c5";
        private const string Root = "https://api.github.com/repos/NousResearch/hermes-agent";
        private const string Directory = "optional-skills/communication/one-three-one-rule";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            var contents = request.RequestUri?.AbsoluteUri switch
            {
                Root + "/git/ref/heads/main" => JsonSerializer.Serialize(new
                {
                    @ref = "refs/heads/main", @object = new { type = "commit", sha = Revision }
                }),
                Root + "/contents/" + Directory + "?ref=" + Revision => JsonSerializer.Serialize(new[]
                {
                    new { type = "file", name = "SKILL.md", path = Directory + "/SKILL.md",
                        sha = "96c1904e7a5732ad34a02076d6e195e067112d80", size = Encoding.UTF8.GetByteCount(Guide) }
                }),
                "https://raw.githubusercontent.com/NousResearch/hermes-agent/" + Revision + "/" + Directory + "/SKILL.md" => Guide,
                _ => throw new InvalidOperationException("Unexpected network request.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(contents) });
        }
    }

    [AvaloniaFact]
    public Task SkillsHubRequiresAnExplicitDownloadAndConsentForTheExactPreview() => WithWindowAsync(async (window, _) =>
    {
        var source = new CatalogSource();
        var skills = window.Host.Library.Skills;
        var hub = new OfficialSkillHub(skills, source, window.Host.Profile.Home);
        var opened = window.SkillHubAsync("one-three-one-rule", hub);
        var catalog = await ModalAsync(window);
        Frame(catalog, "skills-hub");
        Assert.Equal(0, source.Calls);
        foreach (bool install in new[] { false, true })
        {
            catalog.UpdateLayout();
            Click(catalog.GetVisualDescendants().OfType<Button>().Single(b => b.Content is "Download preview"));
            await UntilAsync(() => catalog.Error.IsVisible || catalog.OwnedWindows.Any(w => w.IsVisible), "Missing skill preview.");
            Assert.False(catalog.Error.IsVisible, catalog.Error.Text);
            var review = catalog.OwnedWindows.OfType<Sheet>().Single();
            review.UpdateLayout();
            Assert.Contains(review.Form.Children.OfType<SelectableTextBlock>(), t => t.Text?.Contains(CatalogSource.Revision) == true);
            Assert.Contains(review.Form.Children.OfType<TextBox>(), t => t.IsReadOnly && t.Text?.Contains("Describe one decision.") == true);
            Assert.DoesNotContain(skills.List(), s => s.Name == "one-three-one-rule");
            Click(install ? review.Accept : review.Cancel);
            await UntilAsync(() => catalog.Error.IsVisible || catalog.Form.IsEnabled, "Installation did not finish.");
            Assert.False(catalog.Error.IsVisible, catalog.Error.Text);
            Assert.Equal(install, skills.List().Any(s => s.Name == "one-three-one-rule"));
        }
        Assert.Equal(6, source.Calls);
        Assert.Contains("Describe one decision.", skills.Read("one-three-one-rule"));
        Click(catalog.Cancel);
        await opened;
    });

    [AvaloniaFact]
    public Task PeerEditorValidatesBeforeSavingWithoutOpeningConnections() => WithWindowAsync(async (window, _) =>
    {
        var opened = window.SettingsAsync(connections: true);
        var settings = await ModalAsync(window);
        Frame(settings, "connections");
        var name = settings.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "a2a.json");
        var row = name.GetVisualAncestors().OfType<Grid>().First();
        Click(row.GetVisualDescendants().OfType<Button>().Single(b => b.Content is "Configure"));
        await UntilAsync(() => settings.OwnedWindows.Any(w => w.IsVisible), "No connection editor.");
        var editor = settings.OwnedWindows.OfType<Sheet>().Single();
        editor.UpdateLayout();
        var input = editor.GetVisualDescendants().OfType<TextBox>().Single();
        var path = Path.Combine(window.Host.Profile.Home, "a2a.json");
        input.Text = """{"peers":[{"name":"agent","url":"https://name:password@agent.example/"}]}""";
        Click(editor.Accept);
        Assert.True(editor.Error.IsVisible);
        Assert.False(File.Exists(path));
        input.Text = """{"peers":[{"name":"agent","url":"https://agent.example/","tokenVariable":"PEER_KEY"}]}""";
        Click(editor.Accept);
        await UntilAsync(() => !editor.IsVisible, "Could not save an A2A peer.");
        Assert.Equal(input.Text, File.ReadAllText(path));
        Click(settings.Cancel);
        await opened;
        Assert.Empty(window.Host.Store.List());
    });

    [AvaloniaFact]
    public Task LocalCodeExecutionIsExplicitAndCanBeDisabled() => WithWindowAsync(async (window, _) =>
    {
        var editor = new CodeEditor(null);
        var box = editor.Form.Children.OfType<CheckBox>().Single();
        var fields = editor.Form.Children.OfType<StackPanel>().Single();
        Assert.Null(editor.Value);
        Assert.False(fields.IsVisible);
        box.IsChecked = true;
        Assert.True(fields.IsVisible);
        Assert.Throws<ArgumentException>(() => editor.Value!.Validate());
        var path = Path.Combine(window.Host.Profile.Root, "python.exe");
        fields.Children.OfType<StackPanel>().First().Children.OfType<TextBox>().Single().Text = path;
        Assert.Equal(path, editor.Value!.Interpreter);
        editor.Value.Validate();
        box.IsChecked = false;
        Assert.Null(editor.Value);
        await Task.CompletedTask;
    });
}
