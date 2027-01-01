using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Platform;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Desktop.Views;
using Hermes.Images;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public Task CredentialsAreClearedWhenTheGatewayAddressOrAuthModeChanges() => WithWindowAsync(async (window, _) =>
    {
        var editor = new RemoteConnectionEditor(Token);
        editor.Origin.Text = "https://example.test/one";
        editor.AccessId.Text = "fake-access";
        editor.AccessSecret.Text = "fake-secret";
        editor.ApiKey.Text = "fake-proxy";
        editor.Credential.Text = "fake-token";
        Assert.Equal(3, editor.Headers().Count);
        editor.Origin.Text = "https://example.test/two";
        Assert.Empty(editor.Headers());
        Assert.Empty(editor.Credential.Text!);
        editor.ApiKey.Text = "fake-proxy";
        editor.Credential.Text = "second-token";
        editor.Authentication.SelectedIndex = 1;
        Assert.Empty(editor.Headers());
        Assert.Empty(editor.Credential.Text!);

        var connecting = window.GatewayAsync();
        var sheet = await ModalAsync(window);
        sheet.Form.GetVisualDescendants().OfType<ComboBox>().First().SelectedIndex = 3;
        Frame(sheet, "remote");
        var secret = sheet.Form.GetVisualDescendants().OfType<TextBox>()
            .Single(t => t.PlaceholderText == "Remote gateway credential");
        Assert.NotEqual('\0', secret.PasswordChar);
        Click(sheet.Cancel);
        await connecting;
        Assert.False(window.CurrentChat.Remote);
    });

    [AvaloniaFact]
    public Task GalleryPreviewsOnlyLocalFilesAndRequiresConfirmationForDeletion() => WithWindowAsync(async (window, _) =>
    {
        var folder = Directory.CreateDirectory(Path.Combine(window.Host.Profile.Home, "cache", "generated", "images"));
        string name = $"image-{Guid.NewGuid():N}.png";
        string full = Path.Combine(folder.FullName, name);
        using (var source = AssetLoader.Open(new Uri("avares://Hermes.Desktop/Assets/icon.png")))
        await using (var target = File.Create(full)) await source.CopyToAsync(target, Token);
        string id = Assert.Single(window.Host.Images.List());
        var gallery = window.GalleryAsync(id);
        var sheet = await ModalAsync(window);
        Assert.NotNull(Assert.Single(sheet.Form.Children.OfType<Image>()).Source);
        Frame(sheet, "gallery");
        Button Action(string label) => sheet.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == label);
        Click(Action("Delete…"));
        await UntilAsync(() => sheet.OwnedWindows.OfType<Sheet>().Any(), "Missing image deletion confirmation.");
        Click(Assert.Single(sheet.OwnedWindows.OfType<Sheet>()).Cancel);
        Assert.True(File.Exists(full));
        Click(Action("Attach to draft"));
        await gallery;
        Assert.Equal(name, Assert.Single(window.CurrentChat.Files).Name);
        Assert.Empty(window.Host.Store.List());
        gallery = window.GalleryAsync(id);
        sheet = await ModalAsync(window);
        Click(Action("Delete…"));
        await UntilAsync(() => sheet.OwnedWindows.OfType<Sheet>().Any(), "Missing image deletion confirmation.");
        Click(Assert.Single(sheet.OwnedWindows.OfType<Sheet>()).Accept);
        await UntilAsync(() => !File.Exists(full) && !sheet.OwnedWindows.Any(), "Image was not deleted.");
        Click(sheet.Cancel);
        await gallery;
        Assert.Equal(name, Assert.Single(window.CurrentChat.Files).Name);
        await Assert.ThrowsAsync<InvalidOperationException>(() => window.GalleryAsync(id));
    });

    [AvaloniaFact]
    public Task ImageSettingsRoundTripDropsCredentialsWhenChangingRoute() => WithWindowAsync(async (window, _) =>
    {
        var settings = window.SettingsAsync(images: true);
        var sheet = await ModalAsync(window);
        var fields = sheet.GetVisualDescendants().OfType<TextBox>().ToList();
        var variable = fields.Single(f => f.PlaceholderText == "Image key variable");
        var address = fields.Single(f => f.PlaceholderText == "Image API base URL");
        variable.Text = "PREVIOUS_API_KEY";
        address.Text = "https://example.test/v1";
        Assert.Empty(variable.Text!);
        fields.Single(f => f.PlaceholderText == "Image model ID").Text = "new-image-model";
        Frame(sheet, "images-settings");
        Click(sheet.Accept);
        Assert.True(await settings);
        var image = Assert.IsType<ImageOptions>(window.Host.Profile.Load().Images);
        Assert.Equal("new-image-model", image.Model);
        Assert.Null(image.KeyVariable);
    }, host => host.Configure(host.Settings with { Images = new ImageOptions("http://localhost:6666/v1", "original") }));

    [AvaloniaFact]
    public Task CodingAgentImportsUseTheSelectedFolderAndSeparateConfirmation() => WithWindowAsync(async (window, _) =>
    {
        var source = Directory.CreateTempSubdirectory("HermesSource-");
        try
        {
            foreach (var (folder, kind, file) in new[]
            {
                (".claude", "Claude Code", "CLAUDE.md"), (".codex", "Codex CLI", "AGENTS.md"),
                (".cursor", "Cursor", "AGENTS.md")
            })
            {
                var location = source.CreateSubdirectory(folder);
                File.WriteAllText(Path.Combine(location.FullName, file), "Use plain language.");
                var importing = window.ImportProfileAsync(location.FullName);
                var sheet = await ModalAsync(window);
                window.UpdateLayout();
                sheet.UpdateLayout();
                Assert.Contains(sheet.GetVisualDescendants().OfType<ComboBox>(), c => c.SelectedItem as string == kind);
                var boxes = sheet.Form.Children.OfType<CheckBox>().ToArray();
                Assert.False(boxes[0].IsEnabled);
                Assert.False(boxes[0].IsChecked);
                Assert.False(boxes[^1].IsEnabled);
                Assert.Equal(folder != ".claude", boxes[2].IsEnabled);
                Click(sheet.Accept);
                await UntilAsync(() => sheet.Error.IsVisible || window.OwnedWindows.Any(w => w.Title == "Review import · Hermes"),
                    "No agent instructions preview appeared.");
                Assert.False(sheet.Error.IsVisible, sheet.Error.Text);
                var review = await ModalAsync(window);
                Assert.Contains(review.Form.Children.OfType<TextBlock>(), t => t.Text?.Contains("instructions included") == true);
                Click(review.Cancel);
                await importing;
                Assert.DoesNotContain("imported", window.Host.Profile.Names());
            }
        }
        finally { source.Delete(true); }
    });

    [AvaloniaFact]
    public Task OpenClawPreviewOmitsHistoryAndDoesNotImportUntilConfirmed() => WithWindowAsync(async (window, _) =>
    {
        var folder = Directory.CreateTempSubdirectory("HermesSource-");
        try
        {
            File.WriteAllText(Path.Combine(folder.FullName, "openclaw.json"),
                """{"agents":{"defaults":{"model":{"primary":"openai/example"}}},"env":{"token":"skip-this-key"}}""");
            var workspace = folder.CreateSubdirectory("workspace");
            File.WriteAllText(Path.Combine(workspace.FullName, "SOUL.md"), "Use plain language.");
            var importing = window.ImportProfileAsync(folder.FullName);
            var sheet = await ModalAsync(window);
            var sessions = sheet.Form.Children.OfType<CheckBox>().Single(c => c.Content is "Saved conversations (Hermes only)");
            Assert.False(sessions.IsEnabled);
            Assert.False(sessions.IsChecked);
            Click(sheet.Accept);
            await UntilAsync(() => sheet.Error.IsVisible || window.OwnedWindows.Any(w => w.Title == "Review import · Hermes"),
                "No migration preview appeared.");
            Assert.False(sheet.Error.IsVisible, sheet.Error.Text);
            var review = await ModalAsync(window);
            Assert.DoesNotContain("imported", window.Host.Profile.Names());
            Assert.DoesNotContain(review.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("skip-this-key") == true);
            Click(review.Accept);
            await UntilAsync(() => window.OwnedWindows.Any(w => w.Title == "Profile imported · Hermes"), "Import failed.");
            Click((await ModalAsync(window)).Cancel);
            await importing;
            var imported = new Profile(window.Host.Profile.Root, "imported");
            Assert.Equal("Use plain language.", imported.ReadIdentity()?.Trim());
            Assert.DoesNotContain("skip-this-key", File.ReadAllText(imported.SettingsPath));
            Assert.Equal("default", window.Host.Profile.Name);
        }
        finally { folder.Delete(true); }
    });
}
