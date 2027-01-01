using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Desktop.Views;
using Hermes.LocalModels;
using Hermes.LocalModels.Tests;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static bool VisibleLabel(Sheet sheet, string phrase)
    {
        sheet.UpdateLayout();
        return sheet.GetVisualDescendants().OfType<TextBlock>()
            .Any(text => text.IsEffectivelyVisible && text.Text?.Contains(phrase, StringComparison.Ordinal) == true);
    }

    [AvaloniaFact]
    public Task DesktopModelLibraryExplainsEstimatesFiltersAndNeverOffersSplitFilesForLaunch() =>
        WithWindowAsync(async (window, _) =>
        {
            window.CurrentChat.Draft = "keep me";
            var opening = window.ManageLocalModelAsync();
            var view = await ModalAsync(window);
            Assert.False(ButtonNamed(view, "Copy to profile…").IsEnabled);
            Click(ButtonNamed(view, "Model library…"));
            var library = await ChildEditorAsync(view, "Model library");
            var catalog = LocalModelCatalog.Read();
            var split = catalog.Models.First(item => !item.Standalone);
            Assert.True(VisibleLabel(library, "CPU text models"));
            Assert.True(VisibleLabel(library, "Assemble first"));
            Assert.True(VisibleLabel(library, "does not download"));
            Assert.DoesNotContain(library.GetVisualDescendants().OfType<Button>(), b => b.Content as string == "Use file");
            Frame(library, "model-catalog");
            var filter = SetupInput(library, "Filter by model name");
            filter.Text = "not-a-model-in-the-catalog";
            await UntilAsync(() => VisibleLabel(library, "No matching models"), "The empty filter result was missing.");
            filter.Text = split.Id;
            await UntilAsync(() => VisibleLabel(library, split.DisplayName), "The matching model was missing.");
            Assert.True(VisibleLabel(library, "Assemble first"));
            Frame(library, "model-assembly-catalog");
            Click(ButtonNamed(library, "Profile copies"));
            Assert.True(VisibleLabel(library, "0 local copies"));
            Click(library.Cancel);
            Click(view.Cancel);
            await opening.WaitAsync(Token);
            Assert.Equal("keep me", window.CurrentChat.Draft);
            Assert.Empty(window.Host.Store.List());
        });

    [AvaloniaTheory]
    [InlineData("decline")]
    [InlineData("approve")]
    [InlineData("changed")]
    [InlineData("pause")]
    public Task DesktopModelLibraryCopiesOnlyAReviewedSelectionWithoutLaunching(string action) =>
        WithWindowAsync(async (window, _) =>
        {
            const string modelName = "Field notes";
            var host = window.Host;
            string source = Path.Combine(host.Profile.Root, "model.gguf");
            byte[] data = GgufFixture.Model(name: modelName);
            await File.WriteAllBytesAsync(source, data, Token);
            window.CurrentChat.Draft = "My draft";
            var opening = window.ManageLocalModelAsync();
            var view = await ModalAsync(window);
            var input = SetupInput(view, "Absolute path to a GGUF file");
            input.Text = source;
            var button = ButtonNamed(view, "Copy to profile…");
            await UntilAsync(() => button.IsEnabled, "Copy was disabled.");
            Click(button);
            var review = await ChildEditorAsync(view, "Copy model to profile");
            var preview = Assert.Single(review.Form.Children.OfType<SelectableTextBlock>()).Text;
            Assert.Contains(source, preview);
            Assert.Contains("SHA-256", preview);
            Assert.Contains("Destination", preview);
            Assert.Contains("separate review", preview);
            Assert.False(view.Accept.IsEnabled);
            Assert.Empty(await host.ListStagedModelsAsync(Token));
            if (action == "approve") Frame(review, "model-stage");
            if (action == "pause") host.Pause.Engage("pause");
            if (action == "changed") input.Text = source + ".different";
            Click(action == "decline" ? review.Cancel : review.Accept);
            await UntilAsync(() => button.IsEffectivelyEnabled, "The review did not finish.");
            var saved = await host.ListStagedModelsAsync(Token);
            Assert.False(view.Accept.IsEnabled);
            Assert.Equal(data, await File.ReadAllBytesAsync(source, Token));
            if (action == "approve")
            {
                var item = Assert.Single(saved);
                Assert.Equal(item.ModelPath, input.Text);
                Assert.Equal(data, await File.ReadAllBytesAsync(item.ModelPath, Token));
                Assert.NotEqual(source, item.ModelPath);
                Assert.True(VisibleLabel(view, "from this profile"));
                input.Text = source;
                Assert.False(VisibleLabel(view, "from this profile"));
                Click(ButtonNamed(view, "Model library…"));
                var library = await ChildEditorAsync(view, "Model library");
                Assert.True(VisibleLabel(library, "1 local copy"));
                Assert.True(VisibleLabel(library, item.Model));
                Frame(library, "model-library");
                Click(ButtonNamed(library, "Use file"));
                await UntilAsync(() => input.Text == item.ModelPath && button.IsEffectivelyEnabled,
                    "The stored model did not return to the inspector.");
                Assert.False(view.Accept.IsEnabled);
                Click(ButtonNamed(view, "Inspect file"));
                await UntilAsync(() => VisibleLabel(view, "RAM estimate") || view.Error.IsVisible, "Inspection did not finish.");
                Assert.False(view.Error.IsVisible, view.Error.Text);
                input.Text = source;
                Assert.False(view.Accept.IsEnabled);
                Assert.False(VisibleLabel(view, "RAM estimate"));
            }
            else
            {
                Assert.Empty(saved);
                Assert.Equal(action == "changed" ? source + ".different" : source, input.Text);
                if (action == "pause") Assert.True(view.Error.IsVisible);
            }
            Click(view.Cancel);
            await opening.WaitAsync(Token);
            Assert.Equal("My draft", window.CurrentChat.Draft);
            Assert.Empty(host.Store.List());
            Assert.False(File.Exists(source + ".pid"));
        });
}
