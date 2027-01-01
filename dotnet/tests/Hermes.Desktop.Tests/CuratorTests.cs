using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Hermes.Application;
using Hermes.Desktop.Views;
using Hermes.Tools;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static string CuratorFixture(AgentHost host)
    {
        var path = Path.Join(host.Profile.Home, "skills", "reports", "project-digest");
        Directory.CreateDirectory(Path.Join(path, "references"));
        File.WriteAllText(Path.Join(path, "SKILL.md"),
            SkillCatalog.Template("project-digest", "Project report", "Check the latest release notes."));
        File.WriteAllText(Path.Join(path, "references", "notes.md"), "Source material.");
        var now = DateTimeOffset.UtcNow;
        var history = new Dictionary<string, object>
        {
            ["project-digest"] = new { created_by = "agent", source = "profile", state = "active", use_count = 0,
                created_at = now.AddDays(-70), last_activity_at = now.AddDays(-31) }
        };
        File.WriteAllText(Path.Join(host.Profile.Home, "skills", ".usage.json"), JsonSerializer.Serialize(history));
        Assert.True(host.Curator.Inspect(Token).Skills.Single(row => row.Name == "project-digest").CanArchive);
        return path;
    }

    [AvaloniaFact]
    public Task DesktopCuratorReviewsTheWholePackageAndRestoresItsCategory() => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var path = CuratorFixture(host);
        var chat = window.CurrentChat;
        chat.Draft = "/curator run --dry-run";
        chat.Files.Add(DraftImage);
        var browsing = window.SendAsync();
        var library = await ModalAsync(window);
        Assert.Equal("Skill curator · Hermes", library.Title);
        Frame(library, "skill-curator");
        Click(ButtonNamed(library, "Archive"));
        var review = await ModalAsync(window);
        Assert.Equal("Archive", review.Accept.Content);
        var manifest = Assert.Single(review.Form.Children.OfType<TextBox>());
        Assert.True(manifest.IsReadOnly);
        Assert.Contains("skills/reports/project-digest", manifest.Text);
        Assert.Contains("references/notes.md", manifest.Text);
        Assert.Contains("curator/archives/", manifest.Text);
        Assert.True(Directory.Exists(path));
        Frame(review, "curator-archive");
        Click(review.Cancel);
        library = await ModalAsync(window);
        Assert.True(Directory.Exists(path));
        Assert.Empty(host.Curator.Inspect(Token).Archives);
        Click(ButtonNamed(library, "Archive"));
        Click((await ModalAsync(window)).Accept);
        library = await ModalAsync(window);
        var record = Assert.Single(host.Curator.Inspect(Token).Archives);
        Assert.Equal("reports", record.Category);
        Assert.False(Directory.Exists(path));
        Click(ButtonNamed(library, "Show archives"));
        var archives = await ModalAsync(window);
        Click(ButtonNamed(archives, "Restore"));
        review = await ModalAsync(window);
        Assert.Equal("Restore", review.Accept.Content);
        Assert.Contains(record.Id, Assert.Single(review.Form.Children.OfType<TextBox>()).Text);
        Click(review.Accept);
        Click((await ModalAsync(window)).Cancel);
        await browsing;
        Assert.False(chat.HasWarning, chat.Warning);
        Assert.Empty(chat.Draft);
        Assert.Same(DraftImage, Assert.Single(chat.Files));
        Assert.Equal("Source material.", File.ReadAllText(Path.Join(path, "references", "notes.md")));
        var status = host.Curator.Inspect(Token);
        Assert.Empty(status.Archives);
        Assert.Equal(CuratorRecommendation.Active, status.Skills.Single(row => row.Name == "project-digest").Recommendation);
        Assert.Empty(host.Store.List());
    });

    [AvaloniaTheory]
    [InlineData("pin reports/project-digest", "unpin project-digest")]
    [InlineData("pause", "resume")]
    public Task DesktopCuratorChangesAreLocalAndIndividuallyReviewed(string change, string undo) =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var path = CuratorFixture(host);
            var chat = window.CurrentChat;
            chat.Draft = "/curator " + change;
            var declining = window.SendAsync();
            Click((await ModalAsync(window)).Cancel);
            await declining;
            Assert.Equal("/curator " + change, chat.Draft);
            Assert.True(host.Curator.Inspect(Token).Skills.Single(g => g.Name == "project-digest").CanArchive);
            foreach (var action in new[] { change, undo })
            {
                chat.Draft = "/curator " + action;
                var sending = window.SendAsync();
                var review = await ModalAsync(window);
                Assert.Equal("Review curator change · Hermes", review.Title);
                Click(review.Accept);
                await sending;
                Assert.True(chat.IsNotice, chat.Warning);
                Assert.Empty(chat.Draft);
                var status = host.Curator.Inspect(Token);
                Assert.Equal(action == undo, status.Skills.Single(g => g.Name == "project-digest").CanArchive);
                Assert.True(Directory.Exists(path));
                Assert.Empty(host.Store.List());
            }
        });

    [AvaloniaTheory]
    [InlineData("guide")]
    [InlineData("draft")]
    [InlineData("permissions")]
    [InlineData("bundle")]
    [InlineData("policy")]
    public Task DesktopCuratorDoesNotTransferArchiveApproval(string change) => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var path = CuratorFixture(host);
        var chat = window.CurrentChat;
        chat.Draft = "/curator archive project-digest";
        var archiving = window.SendAsync();
        var review = await ModalAsync(window);
        switch (change)
        {
            case "guide":
                File.AppendAllText(Path.Join(path, "references", "notes.md"), " Later change.");
                break;
            case "draft": chat.Draft = "A later question"; break;
            case "permissions":
                host.ConfigureTemporary(host.Settings with { DisabledToolsets = Toolset.Skills });
                break;
            case "bundle":
                var edit = host.Bundles.ReviewSave("weekly-report", ["project-digest"]);
                await host.Bundles.ApplyAsync(edit, Token);
                break;
            case "policy":
                var pausing = host.Curator.Review(CuratorAction.Pause);
                Assert.True(await host.Curator.ApplyAsync(pausing, (_, _) => Task.FromResult(true), Token));
                break;
        }
        Click(review.Accept);
        await archiving;
        Assert.Equal(change == "draft" ? "A later question" : "/curator archive project-digest", chat.Draft);
        Assert.True(Directory.Exists(path));
        Assert.Empty(host.Curator.Inspect(Token).Archives);
        Assert.Empty(host.Store.List());
    });

    [AvaloniaTheory]
    [InlineData("/q /curator pause")]
    [InlineData("/s /curator pin report")]
    [InlineData("/curator pin")]
    [InlineData("/curator archive alpha beta")]
    [InlineData("/curator archive --all")]
    [InlineData("/curator restore unknown")]
    [InlineData("/curator run --force")]
    [InlineData("/curator execute script")]
    public Task DesktopCuratorRejectsInvalidOrQueuedControlsLocally(string text) => WithWindowAsync(async (window, _) =>
    {
        var chat = window.CurrentChat;
        chat.Draft = text;
        await window.SendAsync();
        Assert.True(chat.HasWarning);
        Assert.False(chat.IsNotice);
        Assert.Equal(text, chat.Draft);
        Assert.Empty(chat.LocalQueue);
        Assert.Empty(window.Host.Store.List());
        Assert.False(Directory.Exists(Path.Join(window.Host.Profile.Home, "curator")));
    });
}
