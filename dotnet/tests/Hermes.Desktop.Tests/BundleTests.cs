using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Desktop.Views;
using Hermes.Tools;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static async Task InstallDemoBundleAsync(AgentHost host)
    {
        await host.Library.Skills.SaveAsync("release-report",
            SkillCatalog.Template("release-report", "Standalone guide.", "Shadowed guide."), cancellationToken: Token);
        await host.Library.Skills.SaveAsync("read-report",
            SkillCatalog.Template("read-report", "Read the report.", "Review the changes."), cancellationToken: Token);
        await host.Library.Skills.SaveAsync("review-notes",
            SkillCatalog.Template("review-notes", "Prepare release notes.", "Write a concise summary."), cancellationToken: Token);
        var edit = host.Bundles.ReviewSave("Release Report", ["read-report", "missing-guide", "review-notes"],
            "Review changes before publishing notes.", "Use the supplied guides in order.");
        await host.Bundles.ApplyAsync(edit, Token);
    }

    private static int ReviewGuideUsage(AgentHost host)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Join(host.Profile.Home, "skills", ".usage.json")));
        return json.RootElement.GetProperty("read-report").GetProperty("use_count").GetInt32();
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task DesktopBundlePreviewSendsExactlyOneOrderedMessageAfterConsent(bool existing) =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var chat = window.CurrentChat;
            await InstallDemoBundleAsync(host);
            if (existing)
            {
                chat.Draft = "Hello";
                await window.SendAsync();
            }
            int rows = chat.Items.Count;
            const string line = "/RELEASE_REPORT Summarize @missing.md and /pause literally";
            chat.Draft = line;
            var dismissed = window.SendAsync();
            var review = await ModalAsync(window);
            Assert.Equal("Review skill bundle · Hermes", review.Title);
            Assert.Equal("Send once", review.Accept.Content);
            Assert.Equal(0, ReviewGuideUsage(host));
            Click(review.Cancel);
            await dismissed;
            Assert.Equal(line, chat.Draft);
            Assert.Equal(rows, chat.Items.Count);
            var sending = window.SendAsync();
            review = await ModalAsync(window);
            var preview = Assert.Single(review.Form.Children.OfType<TextBox>());
            Assert.True(preview.IsReadOnly);
            Assert.NotNull(preview.Text);
            Assert.Contains("Missing   missing-guide", preview.Text);
            Assert.Contains("Loaded   read-report, review-notes", preview.Text);
            Assert.DoesNotContain("Shadowed guide", preview.Text);
            Assert.Contains("@missing.md and /pause literally", preview.Text);
            Assert.True(preview.Text.IndexOf("Review the changes.", StringComparison.Ordinal) <
                preview.Text.IndexOf("Write a concise summary.", StringComparison.Ordinal));
            Frame(review, "bundle-message");
            Click(review.Accept);
            await sending;
            Assert.False(chat.HasWarning, chat.Warning);
            Assert.False(host.Pause.IsPaused);
            Assert.NotNull(chat.Id);
            var inputs = host.Store.Messages(chat.Id).Where(m => m.Role == "user").ToArray();
            Assert.Equal(existing ? 2 : 1, inputs.Length);
            Assert.EndsWith(inputs[^1].Content, preview.Text);
            Assert.Contains("Skill bundle · Release Report", inputs[^1].Content);
            Assert.Empty(chat.Draft);
            Assert.Equal(1, ReviewGuideUsage(host));
        });

    [AvaloniaTheory]
    [InlineData("replace")]
    [InlineData("draft")]
    [InlineData("file")]
    [InlineData("route")]
    [InlineData("disabled")]
    [InlineData("pause")]
    public Task DesktopBundleConsentCannotBeTransferred(string change) =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            var host = window.Host;
            await InstallDemoBundleAsync(host);
            chat.Draft = "/release-report Today";
            var submitting = window.SendAsync();
            var review = await ModalAsync(window);
            switch (change)
            {
                case "replace":
                    await host.Library.Skills.SaveAsync("read-report",
                        SkillCatalog.Template("read-report", "Read the report.", "Another guide."), cancellationToken: Token);
                    break;
                case "draft": chat.Draft = "More recent draft"; break;
                case "file": chat.Files.Add(DraftImage); break;
                case "route": host.ConfigureTemporary(host.Settings with { Model = "other" }); break;
                case "disabled": host.ConfigureTemporary(host.Settings with { DisabledToolsets = Toolset.Skills }); break;
                case "pause": host.Pause.Engage(); break;
            }
            Click(review.Accept);
            await submitting;
            Assert.Empty(host.Store.List());
            Assert.Equal(0, ReviewGuideUsage(host));
            Assert.Equal(change == "draft" ? "More recent draft" : "/release-report Today", chat.Draft);
            if (change == "file") Assert.Same(DraftImage, Assert.Single(chat.Files));
        });

    [AvaloniaTheory]
    [InlineData("/q /release-report Today")]
    [InlineData("/q edit 1 /bundles")]
    [InlineData("/s /release_report Reviewed")]
    [InlineData("/q /bundle")]
    public Task DesktopBundleShortcutsStayOutOfQueues(string value) =>
        WithWindowAsync(async (window, _) =>
        {
            await InstallDemoBundleAsync(window.Host);
            window.CurrentChat.Draft = value;
            await window.SendAsync();
            Assert.Contains("Nothing was queued or sent", window.CurrentChat.Warning);
            Assert.Empty(window.CurrentChat.LocalQueue);
            Assert.Empty(window.Host.Store.List());
            Assert.Equal(value, window.CurrentChat.Draft);
        });

    [AvaloniaFact]
    public Task DesktopBundleRemovedAfterListingDoesNotInvokeShadowedLocalGuide() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var chat = window.CurrentChat;
            await InstallDemoBundleAsync(host);
            chat.Draft = "/bundles";
            var browsing = window.SendAsync();
            var list = await ModalAsync(window);
            Assert.Equal("Skill bundles · Hermes", list.Title);
            Frame(list, "skill-bundles");
            Click(ButtonNamed(list, "Insert"));
            await browsing;
            Assert.StartsWith("/release-report", chat.Draft);
            await host.Bundles.ApplyAsync(host.Bundles.ReviewDelete("release-report"), Token);
            await window.SendAsync();
            Assert.Contains("missing or ambiguous", chat.Warning);
            Assert.Empty(chat.Items);
            Assert.Empty(host.Store.List());
            Assert.StartsWith("/release-report", chat.Draft);
        });

    [AvaloniaFact]
    public Task DesktopBundleChangesRequireFullReviewAndNeverChangeTheGuides() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var chat = window.CurrentChat;
            await InstallDemoBundleAsync(host);
            chat.Draft = "/bundles";
            var browsing = window.SendAsync();
            var list = await ModalAsync(window);
            Click(ButtonNamed(list, "New bundle"));
            var form = await ModalAsync(window);
            Assert.Equal("New skill bundle · Hermes", form.Title);
            form.UpdateLayout();
            var fields = form.Form.GetVisualDescendants().OfType<TextBox>().ToArray();
            Assert.Single(fields, f => f.PlaceholderText == "Bundle name").Text = "Daily Notes";
            Assert.Single(fields, f => f.PlaceholderText == "Ordered skill names").Text = "review-notes\nread-report";
            Frame(form, "bundle-editor");
            Click(form.Accept);
            var confirmation = await ModalAsync(window);
            Assert.Equal("Save bundle", confirmation.Accept.Content);
            Assert.Null(host.Bundles.Get("daily-notes"));
            Assert.Contains("review-notes", Assert.Single(confirmation.Form.Children.OfType<TextBox>()).Text);
            Click(confirmation.Accept);
            list = await ModalAsync(window);
            Assert.Equal(["review-notes", "read-report"], host.Bundles.Get("daily-notes")!.Skills);
            Click(ButtonNamed(list, "Edit"));
            form = await ModalAsync(window);
            Click(ButtonNamed(form, "Remove"));
            confirmation = await ModalAsync(window);
            Assert.Equal("Remove bundle", confirmation.Accept.Content);
            Assert.Contains("Before", Assert.Single(confirmation.Form.Children.OfType<TextBox>()).Text);
            Assert.Equal(2, host.Bundles.List().Count);
            Click(confirmation.Cancel);
            list = await ModalAsync(window);
            Assert.Equal(2, host.Bundles.List().Count);
            Click(ButtonNamed(list, "Edit"));
            Click(ButtonNamed(await ModalAsync(window), "Remove"));
            Click((await ModalAsync(window)).Accept);
            list = await ModalAsync(window);
            Assert.Single(host.Bundles.List());
            Click(list.Cancel);
            await browsing;
            Assert.Empty(chat.Items);
            Assert.Equal(0, ReviewGuideUsage(host));
            Assert.Contains("Write a concise summary", host.Library.Skills.Read("review-notes"));
            Assert.Empty(chat.Draft);
        });
}
