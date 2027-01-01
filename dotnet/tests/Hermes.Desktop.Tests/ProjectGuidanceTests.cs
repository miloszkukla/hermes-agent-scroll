using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Application;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaTheory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public Task DesktopProjectGuidanceReviewsInspectionThenFinalFile(bool exists, bool save) =>
        WithWindowAsync(async (window, provider) =>
        {
            var chat = window.CurrentChat;
            const string prior = "# Contributor guide\r\n\r\nKeep release notes in Markdown.\r\n";
            string file = Path.Combine(chat.Workspace!, "AGENTS.md");
            if (exists) File.WriteAllText(file, prior);
            provider.NextAction = new("inspect", "read_file", """{"path":"release notes.md"}""");
            chat.Draft = "/init Include test commands";
            var generate = window.SendAsync();
            var access = await ModalAsync(window);
            Assert.Equal("Review project access · Hermes", access.Title);
            string details = Assert.Single(access.GetVisualDescendants().OfType<SelectableTextBlock>()).Text!;
            Assert.Contains("Include test commands", details);
            Assert.Contains(file, details);
            Assert.Equal(exists, details.Contains("Keep release notes", StringComparison.Ordinal));
            Assert.NotNull(provider.NextAction);
            Click(access.Accept);
            await UntilAsync(() => !access.IsVisible, "The access review did not close.");
            var write = await ModalAsync(window);
            Assert.Equal("Review project guidance · Hermes", write.Title);
            Assert.Equal("Save AGENTS.md", write.Accept.Content);
            Assert.Equal("Preview only", write.Cancel.Content);
            Assert.Null(provider.NextAction);
            Assert.Equal(exists, File.Exists(file));
            if (exists) Assert.Equal(prior, File.ReadAllText(file));
            string review = Assert.Single(write.GetVisualDescendants().OfType<SelectableTextBlock>()).Text!;
            Assert.Contains("## Next steps", review);
            Assert.Contains("<!-- hermes:init:start -->", review);
            if (exists && save) Frame(write, "guidance-review");
            Click(save ? write.Accept : write.Cancel);
            await generate.WaitAsync(TimeSpan.FromSeconds(20), Token);
            Assert.False(chat.Busy);
            Assert.Null(chat.Warning);
            Assert.Empty(chat.Draft);
            Assert.Empty(chat.Items);
            Assert.Empty(window.Host.Store.Messages(chat.Id!));
            Assert.True(InspectorShows(window, save ? exists ? "GUIDANCE UPDATED" : "GUIDANCE CREATED" : "PREVIEW ONLY"));
            Assert.True(InspectorShows(window, "## Next steps"));
            if (save)
            {
                var final = File.ReadAllText(file);
                if (exists) Assert.StartsWith(prior, final);
                Assert.Contains("## Next steps", final);
                Assert.Contains("<!-- hermes:init:end -->", final);
                Assert.True(InspectorShows(window, "Start a new chat"));
            }
            else Assert.Equal(prior, File.ReadAllText(file));
        }, ConfigureReferences);

    [AvaloniaFact]
    public Task DesktopProjectGuidanceDeclineKeepsFocusAndRejectsStagedImages() =>
        WithWindowAsync(async (window, provider) =>
        {
            var chat = window.CurrentChat;
            const string draft = "/init Explain project layout";
            chat.Draft = draft;
            chat.Files.Add(DraftImage);
            await window.SendAsync();
            Assert.Contains("attachments", chat.Warning);
            Assert.Same(DraftImage, Assert.Single(chat.Files));
            Assert.Null(chat.Id);
            chat.Files.Clear();
            provider.NextAction = new("inspect", "read_file", """{"path":"release notes.md"}""");
            var generate = window.SendAsync();
            Click((await ModalAsync(window)).Cancel);
            await generate;
            Assert.NotNull(provider.NextAction);
            Assert.Contains("declined", chat.Warning);
            Assert.Equal(draft, chat.Draft);
            Assert.False(File.Exists(Path.Combine(chat.Workspace!, "AGENTS.md")));
            Assert.Empty(chat.Items);
        }, ConfigureReferences);

    [AvaloniaFact]
    public Task DesktopProjectGuidanceReadOnlyAsksOnlyAboutInspectionAndPreservesCurrentDraft() =>
        WithWindowAsync(async (window, provider) =>
        {
            var chat = window.CurrentChat;
            window.Host.Configure(window.Host.Settings with { Access = AccessMode.ReadOnly });
            provider.NextAction = new("inspect", "read_file", """{"path":"release notes.md"}""");
            chat.Draft = "/init";
            var generate = window.SendAsync();
            var access = await ModalAsync(window);
            chat.Draft = "Continue typing a message";
            Click(access.Accept);
            await generate.WaitAsync(TimeSpan.FromSeconds(25), Token);
            Assert.Null(chat.Warning);
            Assert.Equal("Continue typing a message", chat.Draft);
            Assert.True(InspectorShows(window, "PREVIEW ONLY"));
            Assert.False(File.Exists(Path.Combine(chat.Workspace!, "AGENTS.md")));
        }, ConfigureReferences);
}
