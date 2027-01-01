using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Desktop.Views;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaTheory]
    [InlineData("html", true)]
    [InlineData("json", true)]
    [InlineData("md", true)]
    [InlineData("md", false)]
    public Task DesktopSavePreviewMatchesFileAndDoesNotIncludeTheNextDraft(string type, bool accept) =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            var secret = Guid.NewGuid().ToString("N");
            window.Host.ConfigureTemporary(window.Host.Settings, secret);
            var row = window.Host.CreateChat("Customer review", chat.Workspace);
            window.Host.Store.Append(row.Id, new("user", "Read <script> " + secret, Attachments: [DraftImage]));
            window.Host.Store.Append(row.Id, new("assistant", "Check the contents before sending."));
            await window.OpenAsync(row.Id);
            chat = window.CurrentChat;
            string file = Path.Combine(chat.Workspace!, "test notes." + type);
            string command = $"/save {type} \"test notes.{type}\" redact";
            chat.Draft = command;
            var save = window.SendAsync();
            var review = await ModalAsync(window);
            Assert.Equal("Review transcript · Hermes", review.Title);
            Assert.Contains(file, Assert.Single(review.Form.Children.OfType<SelectableTextBlock>()).Text);
            var preview = Assert.Single(review.Form.Children.OfType<TextBox>());
            Assert.True(preview.IsReadOnly);
            Assert.Contains("Check the contents", preview.Text);
            Assert.DoesNotContain(DraftImage.Name, preview.Text);
            Assert.DoesNotContain(DraftImage.DataBase64, preview.Text);
            Assert.DoesNotContain(command, preview.Text);
            Assert.DoesNotContain(secret, preview.Text);
            if (type == "html")
            {
                Assert.DoesNotContain("<script>", preview.Text);
                Assert.Contains("Content-Security-Policy", preview.Text);
            }
            if (accept && type == "md") Frame(review, "transcript-preview");
            Assert.False(File.Exists(file));
            Click(accept ? review.Accept : review.Cancel);
            await save;
            Assert.Equal(accept, File.Exists(file));
            if (accept)
            {
                Assert.Equal(preview.Text, File.ReadAllText(file));
                Assert.True(InspectorShows(window, file));
                Assert.Empty(chat.Draft);
                chat.Draft = command;
                await window.SendAsync().WaitAsync(TimeSpan.FromSeconds(5), Token);
                Assert.True(chat.HasWarning);
                Assert.Equal(preview.Text, File.ReadAllText(file));
            }
            Assert.Equal(command, chat.Draft);
            Assert.Equal(2, window.Host.Store.Messages(row.Id).Count);
        }, ConfigureProject);

    [AvaloniaFact]
    public Task DesktopSaveShowsAllPagesAndRefusesHistoryChangesDuringConsent() =>
        WithWindowAsync(async (window, _) =>
        {
            var row = window.Host.CreateChat("Report", window.CurrentChat.Workspace);
            window.Host.Store.Append(row.Id, new("user", "Start " + new string('a', 8192) + " Last page"));
            await window.OpenAsync(row.Id);
            var chat = window.CurrentChat;
            chat.Draft = "/save md report.md";
            var save = window.SendAsync();
            var review = await ModalAsync(window);
            var preview = Assert.Single(review.Form.Children.OfType<TextBox>());
            string first = preview.Text!;
            Assert.Contains("Start ", first);
            Assert.DoesNotContain("Last page", first);
            Click(ButtonNamed(review, "Next"));
            Assert.Contains("Last page", preview.Text);
            Click(ButtonNamed(review, "Previous"));
            Assert.Equal(first, preview.Text);
            window.Host.Store.Append(row.Id, new("assistant", "Unreviewed answer"));
            Click(review.Accept);
            await save;
            Assert.False(File.Exists(Path.Combine(chat.Workspace!, "report.md")));
            Assert.Equal("/save md report.md", chat.Draft);
            Assert.True(chat.HasWarning);
        }, ConfigureProject);

    [AvaloniaFact]
    public Task DesktopSaveBareCommandOffersPrivateDefaultsAndNeedsSeparateConfirmation() =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "Summarize this project";
            await window.SendAsync();
            chat.Draft = "/save";
            var save = window.SendAsync();
            var options = await ModalAsync(window);
            Assert.Equal("Save transcript · Hermes", options.Title);
            Assert.True(Assert.Single(options.GetVisualDescendants().OfType<CheckBox>()).IsChecked);
            Click(options.Accept);
            var review = await ModalAsync(window);
            Assert.Equal("Save file", review.Accept.Content);
            string path = Assert.Single(review.Form.Children.OfType<SelectableTextBlock>()).Text!;
            Assert.StartsWith(Path.Combine(window.Host.Profile.Home, "sessions", "saved"), path);
            Assert.False(File.Exists(path));
            Click(review.Cancel);
            await save;
            Assert.False(File.Exists(path));
            Assert.Equal("/save", chat.Draft);
        });
}
