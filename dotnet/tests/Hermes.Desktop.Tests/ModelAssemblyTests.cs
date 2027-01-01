using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Core;
using Hermes.Desktop.Views;
using Hermes.LocalModels;
using Hermes.LocalModels.Fixture;
using Hermes.LocalModels.Tests;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static string ModelDigest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    [AvaloniaFact]
    public async Task DesktopModelAssemblyProgressKeepsOnlyTheLatestBoundedSample()
    {
        using var display = new ModelFileProgress();
        display.Start("Checking…");
        var bar = Assert.Single(display.View.Children.OfType<ProgressBar>());
        var label = Assert.Single(display.View.Children.OfType<TextBlock>());
        Assert.True(bar.IsIndeterminate);
        await Task.Run(() =>
        {
            for (int i = 0; i < 10_000; i++) display.Report(new("Hashing sources", i, 10_000));
            display.Report(new("Planning output", 3, 4));
        }, Token);
        display.Refresh();
        Assert.False(bar.IsIndeterminate);
        Assert.Equal(75, bar.Value);
        Assert.Contains("Planning output", label.Text);
        display.Report(new("Verifying", long.MaxValue, 8));
        display.Refresh();
        Assert.Equal(100, bar.Value);
        display.Report(new("Verifying", -1, 0));
        display.Refresh();
        Assert.True(bar.IsIndeterminate);
        display.Stop();
        Assert.False(display.View.IsVisible);
    }

    [AvaloniaTheory]
    [InlineData("match")]
    [InlineData("changed")]
    [InlineData("cancel")]
    public Task DesktopModelAssemblyVerificationKeepsTheOriginalSelectionAndNeverLaunches(string action) =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var initial = host.Settings;
            window.CurrentChat.Draft = "Continue this question";
            string source = Path.Combine(host.Profile.Root, "model.gguf");
            var data = GgufFixture.Model(name: "Field guide");
            await File.WriteAllBytesAsync(source, data, Token);
            var copy = await host.StageModelAsync(source, (_, _) => Task.FromResult(true), Token);
            Assert.NotNull(copy);
            var opening = window.ManageLocalModelAsync();
            var setup = await ModalAsync(window);
            var previous = SetupInput(setup, "Absolute path to a GGUF file");
            previous.Text = source;
            var libraryAction = ButtonNamed(setup, "Model library…");
            Click(libraryAction);
            var library = await ChildEditorAsync(setup, "Model library");
            if (action == "changed")
            {
                data[^1] ^= 1;
                await File.WriteAllBytesAsync(copy.ModelPath, data, Token);
            }
            Click(ButtonNamed(library, "Verify copy"));
            var verify = await ChildEditorAsync(library, "Verify profile copy");
            if (action != "cancel")
            {
                await UntilAsync(() => verify.Cancel.Content as string == "Close", "Verification did not finish.");
                if (action == "match")
                {
                    Assert.False(verify.Error.IsVisible, verify.Error.Text);
                    Assert.True(VisibleLabel(verify, "Checksum matches"));
                    Assert.True(VisibleLabel(verify, ModelDigest(data)));
                    Frame(verify, "model-assembly-verified");
                    InWindow(verify, verify.Cancel);
                }
                else
                {
                    Assert.True(verify.Error.IsVisible);
                    Assert.False(VisibleLabel(verify, "Checksum matches"));
                }
            }
            Click(verify.Cancel);
            Click(library.Cancel);
            await UntilAsync(() => libraryAction.IsEffectivelyEnabled, "Could not return from verification.");
            Assert.Equal(source, previous.Text);
            Assert.False(setup.Accept.IsEnabled);
            Click(setup.Cancel);
            await opening.WaitAsync(Token);
            Assert.Empty(host.Store.List());
            Assert.Equal(initial, host.Settings);
            Assert.Equal("Continue this question", window.CurrentChat.Draft);
            Assert.Equal(data, await File.ReadAllBytesAsync(copy.ModelPath, Token));
        });

    private static async Task<string[]> SplitFilesAsync(MainWindow window, bool metadataFirst = false)
    {
        var files = GgufFixture.Split(metadataFirst);
        var paths = new string[files.Length];
        for (int i = 0; i < files.Length; i++)
        {
            paths[i] = Path.Combine(window.Host.Profile.Root,
                FormattableString.Invariant($"field-notes-{i + 1:D5}-of-{files.Length:D5}.gguf"));
            await File.WriteAllBytesAsync(paths[i], files[i], Token);
        }
        return paths;
    }

    private static async Task<Sheet> SplitPickerAsync(Sheet setup, string first)
    {
        Click(ButtonNamed(setup, "Assemble parts…"));
        var picker = await ChildEditorAsync(setup, "Assemble split model");
        SetupInput(picker, "Absolute path to the first GGUF part").Text = first;
        await UntilAsync(() => picker.Accept.IsEnabled, "The first part could not be reviewed.");
        return picker;
    }

    private static async Task<Sheet> ReviewSplitAsync(Sheet picker)
    {
        Click(picker.Accept);
        await UntilAsync(() => picker.Error.IsVisible || picker.OwnedWindows.OfType<Sheet>().Any(w => w.IsVisible),
            "The part review did not appear.");
        Assert.False(picker.Error.IsVisible, picker.Error.Text);
        return await ChildEditorAsync(picker, "Review model assembly");
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task DesktopModelAssemblyShowsEveryPartAndReturnsToInspectionWithoutLaunch(bool compact) =>
        WithWindowAsync(async (window, _) =>
        {
            if (compact)
            {
                window.Width = window.MinWidth;
                window.Height = window.MinHeight;
                Frame(window, "model-assembly-owner");
                Assert.Equal(window.MinWidth, window.Bounds.Width);
                Assert.Equal(window.MinHeight, window.Bounds.Height);
            }
            var host = window.Host;
            var initial = host.Settings;
            var chat = window.CurrentChat;
            chat.Draft = "Continue writing";
            var attachment = new ChatAttachment("notes.md", "text/plain", "SGVsbG8=");
            chat.Files.Add(attachment);
            string[] parts = await SplitFilesAsync(window, metadataFirst: compact);
            var opening = window.ManageLocalModelAsync();
            var setup = await ModalAsync(window);
            var selected = SetupInput(setup, "Absolute path to a GGUF file");
            selected.Text = parts[0];
            if (compact)
            {
                Frame(setup, "model-assembly-setup");
                Assert.True(setup.Bounds.Width <= window.Bounds.Width);
                InWindow(setup, setup.Cancel);
                InWindow(setup, ButtonNamed(setup, "Assemble parts…"));
            }
            var picker = await SplitPickerAsync(setup, parts[0]);
            if (compact)
            {
                Frame(picker, "model-assembly-parts");
                InWindow(picker, picker.Cancel);
                InWindow(picker, picker.Accept);
            }
            var review = await ReviewSplitAsync(picker);
            Frame(review, compact ? "model-assembly-small" : "model-assembly-wide");
            InWindow(review, review.Cancel);
            InWindow(review, review.Accept);
            Assert.False(setup.Accept.IsEnabled);
            Assert.Equal("Deny", review.Cancel.Content);
            Assert.Equal("Assemble copy", review.Accept.Content);
            if (compact)
            {
                var viewer = review.Form.GetVisualAncestors().OfType<ScrollViewer>().First();
                viewer.ScrollToEnd();
                Frame(review, "model-assembly-destination");
                Assert.True(viewer.Offset.Y > 0);
                InWindow(review, review.Cancel);
                InWindow(review, review.Accept);
            }
            var preview = Assert.Single(review.Form.Children.OfType<SelectableTextBlock>()).Text!;
            var sourceBytes = GgufFixture.Split(compact);
            int position = -1;
            for (int i = 0; i < parts.Length; i++)
            {
                int index = preview.IndexOf(parts[i], StringComparison.Ordinal);
                Assert.True(index > position);
                Assert.Contains($"Part {i + 1} of {parts.Length}", preview);
                Assert.Contains(ModelDigest(sourceBytes[i]), preview);
                position = index;
            }
            var merged = GgufFixture.Combined();
            Assert.Contains("Destination", preview);
            Assert.Contains(ModelDigest(merged), preview);
            Assert.Empty(await host.ListStagedModelsAsync(Token));
            Click(review.Accept);
            await UntilAsync(() => picker.Error.IsVisible || selected.Text != parts[0], "Assembly did not finish.");
            Assert.False(picker.Error.IsVisible, picker.Error.Text);
            var saved = Assert.Single(await host.ListStagedModelsAsync(Token));
            Assert.Contains(saved.ModelPath, preview);
            Assert.Equal(saved.ModelPath, selected.Text);
            Assert.Equal(merged, await File.ReadAllBytesAsync(saved.ModelPath, Token));
            Assert.Equal(ModelDigest(merged), (await host.VerifyStagedModelAsync(saved.ModelPath, token: Token)).Sha256);
            for (int i = 0; i < parts.Length; i++) Assert.Equal(sourceBytes[i], await File.ReadAllBytesAsync(parts[i], Token));
            Assert.False(setup.Accept.IsEnabled);
            Assert.True(VisibleLabel(setup, "Inspect the file before launch"));
            if (LocalServerSupport.IsSupported)
            {
                SetupInput(setup, "Absolute path to llama-server").Text = FakeServer.Prepare(host.Profile.Root);
                Click(ButtonNamed(setup, "Inspect file"));
                await UntilAsync(() => setup.Accept.IsEnabled || setup.Error.IsVisible, "Inspection did not finish.");
                Assert.False(setup.Error.IsVisible, setup.Error.Text);
                Click(setup.Accept);
                var launch = await ChildEditorAsync(setup, "Run this local model?");
                Assert.Equal("Launch once", launch.Accept.Content);
                Click(launch.Cancel);
                await UntilAsync(() => setup.Error.IsVisible, "Launch denial did not return to setup.");
            }
            Click(setup.Cancel);
            await opening.WaitAsync(Token);
            Assert.False(File.Exists(saved.ModelPath + ".pid"));
            Assert.Equal(initial, host.Settings);
            Assert.Same(chat, window.CurrentChat);
            Assert.Equal("Continue writing", chat.Draft);
            Assert.Same(attachment, Assert.Single(chat.Files));
            chat.Files.Clear();
            Assert.Empty(host.Store.List());
        });

    [AvaloniaTheory]
    [InlineData("decline")]
    [InlineData("cancel")]
    [InlineData("missing")]
    [InlineData("pause")]
    [InlineData("selection")]
    [InlineData("changed")]
    public Task DesktopModelAssemblyRefusesStaleOrFailedPlansAndPreservesTheSingleFileSelection(string scenario) =>
        WithWindowAsync(async (window, _) =>
        {
            if (scenario == "changed" && OperatingSystem.IsWindows()) return;
            var host = window.Host;
            window.CurrentChat.Draft = "Save this question";
            var parts = await SplitFilesAsync(window);
            var opening = window.ManageLocalModelAsync();
            var setup = await ModalAsync(window);
            var model = SetupInput(setup, "Absolute path to a GGUF file");
            var previous = LocalServerSupport.IsSupported ? await InspectLocalModelAsync(window, setup) : parts[1];
            model.Text = previous;
            string? program = LocalServerSupport.IsSupported ? SetupInput(setup, "Absolute path to llama-server").Text : null;
            var output = SetupInput(setup, "Output token limit");
            output.Text = "512";
            var action = ButtonNamed(setup, "Assemble parts…");
            var picker = await SplitPickerAsync(setup, parts[0]);
            if (scenario == "missing")
            {
                File.Delete(parts[1]);
                Click(picker.Accept);
                await UntilAsync(() => picker.Error.IsVisible, "A missing part was accepted.");
                Assert.Empty(picker.OwnedWindows);
                Click(picker.Cancel);
            }
            else if (scenario == "cancel")
            {
                Click(picker.Accept);
                Click(picker.Cancel);
            }
            else
            {
                var review = await ReviewSplitAsync(picker);
                if (scenario == "pause") host.Pause.Engage("pause");
                if (scenario == "selection") model.Text = previous = parts[1];
                if (scenario == "changed")
                {
                    var bytes = await File.ReadAllBytesAsync(parts[1], Token);
                    bytes[^1] ^= 1;
                    await File.WriteAllBytesAsync(parts[1], bytes, Token);
                }
                Click(scenario == "decline" ? review.Cancel : review.Accept);
                if (scenario is "pause" or "changed")
                {
                    await UntilAsync(() => picker.Error.IsVisible, "A stale assembly was not rejected.");
                    Click(picker.Cancel);
                }
            }
            await UntilAsync(() => action.IsEffectivelyEnabled, "Assembly was not released.");
            Assert.Equal(previous, model.Text);
            Assert.Equal("512", output.Text);
            if (LocalServerSupport.IsSupported)
            {
                Assert.Equal(program, SetupInput(setup, "Absolute path to llama-server").Text);
                Assert.Equal(scenario != "selection", setup.Accept.IsEnabled);
            }
            Assert.Empty(await host.ListStagedModelsAsync(Token));
            Click(setup.Cancel);
            await opening.WaitAsync(Token);
            Assert.Equal("Save this question", window.CurrentChat.Draft);
            Assert.Empty(host.Store.List());
        });
}
