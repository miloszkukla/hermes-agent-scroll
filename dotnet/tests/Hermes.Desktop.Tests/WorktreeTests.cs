using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Tools.Tests;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaTheory]
    [InlineData("approve")]
    [InlineData("cancel")]
    [InlineData("pause")]
    [InlineData("changed")]
    [InlineData("deny")]
    [InlineData("occupied")]
    [InlineData("create")]
    [InlineData("add")]
    public Task DesktopWorktreeCreationReviewsTheCompleteManifestAndKeepsTheOriginalWorkspace(string decision) =>
        WithWindowAsync(async (window, _) =>
        {
            var root = Directory.CreateTempSubdirectory("HermesProject-");
            try
            {
                var host = window.Host;
                var chat = window.CurrentChat;
                host.Configure(host.Settings with { Access = AccessMode.Ask });
                var workspace = chat.Workspace = root.FullName;
                var commit = WorktreeFixture.Create(workspace);
                var path = Path.Join(workspace, ".worktrees", "release");
                var admin = Path.Join(workspace, ".git", "worktrees", "release");
                chat.Files.Add(DraftImage);
                chat.Draft = decision == "approve" ? "/worktree list" :
                    decision is "add" or "create" ? $"/worktree {decision} release" : "/worktree new release";
                var sending = window.SendAsync();
                if (decision == "approve")
                {
                    var list = await ModalAsync(window);
                    Assert.Equal("Git worktrees · Hermes", list.Title);
                    Click(ButtonNamed(list, "New worktree"));
                    var name = await ModalAsync(window);
                    SetupInput(name, "Checkout name").Text = "release";
                    Click(name.Accept);
                }
                var review = await ModalAsync(window);
                Assert.Equal("Create worktree", review.Accept.Content);
                var text = Assert.Single(review.Form.Children.OfType<TextBox>());
                Assert.True(text.IsReadOnly);
                Assert.Contains(commit, text.Text);
                Assert.Contains("report.md", text.Text);
                Assert.Contains("release", text.Text);
                Assert.False(Directory.Exists(path));
                Assert.False(Directory.Exists(admin));
                if (decision == "approve") Frame(review, "worktree-create");
                if (decision == "pause") host.Pause.Engage("Testing pause");
                if (decision == "changed") chat.Draft = "A different draft";
                if (decision == "deny")
                    host.Profile.Save(host.Profile.Load() with { Access = AccessMode.ReadOnly });
                if (decision == "occupied")
                {
                    Directory.CreateDirectory(path);
                    File.WriteAllText(Path.Join(path, "keep.md"), "mine");
                }
                Click(decision == "cancel" ? review.Cancel : review.Accept);
                if (decision is "approve" or "create" or "add")
                {
                    var result = await ModalAsync(window);
                    Assert.Equal("Worktree created · Hermes", result.Title);
                    Assert.True(File.Exists(Path.Join(admin, "locked")));
                    Assert.Equal("Status\n", File.ReadAllText(Path.Join(path, "report.md")));
                    Assert.Equal(commit, File.ReadAllText(Path.Join(admin, "HEAD")).Trim());
                    Click(result.Cancel);
                }
                await sending;
                Assert.Equal("ref: refs/heads/main\n", File.ReadAllText(Path.Join(workspace, ".git", "HEAD")));
                Assert.Equal(workspace, chat.Workspace);
                Assert.Same(DraftImage, Assert.Single(chat.Files));
                Assert.Empty(host.Store.List());
                if (decision is "approve" or "create" or "add")
                {
                    Assert.Empty(chat.Draft);
                    Assert.True(chat.IsNotice, chat.Warning);
                }
                else
                {
                    Assert.False(Directory.Exists(admin));
                    Assert.False(File.Exists(Path.Join(path, ".git")));
                    Assert.Equal(decision == "changed" ? "A different draft" : "/worktree new release", chat.Draft);
                    if (decision == "occupied") Assert.Equal("mine", File.ReadAllText(Path.Join(path, "keep.md")));
                    else Assert.False(Directory.Exists(path));
                }
                chat.Files.Clear();
                chat.Draft = "";
                chat.Workspace = null;
            }
            finally { root.Delete(true); }
        });

    [AvaloniaTheory]
    [InlineData("audit")]
    [InlineData("prune --dry-run")]
    [InlineData("decline")]
    [InlineData("linked")]
    public Task DesktopWorktreeAuditRequiresSeparateConsentToVisitAnotherCheckout(string action) =>
        WithWindowAsync(async (window, _) =>
        {
            var root = Directory.CreateTempSubdirectory("HermesWorktrees-");
            try
            {
                var workspace = Path.Join(root.FullName, "project");
                var peer = Path.Join(root.FullName, "review");
                WorktreeFixture.Create(workspace);
                WorktreeFixture.Register(workspace, peer);
                File.WriteAllText(Path.Join(peer, "report.md"), "Edited by a reviewer\n");
                var chat = window.CurrentChat;
                window.Host.Configure(window.Host.Settings with { Access = AccessMode.ReadOnly });
                chat.Workspace = action == "linked" ? peer : workspace;
                chat.Draft = action == "prune --dry-run" ? "/worktree prune --dry-run" : "/worktree";
                var sending = window.SendAsync();
                if (action == "linked")
                {
                    var access = await ModalAsync(window);
                    Assert.Equal("Inspect once", access.Accept.Content);
                    Assert.Contains("project", Assert.Single(access.Form.Children.OfType<TextBox>()).Text);
                    Click(access.Accept);
                }
                var list = await ModalAsync(window);
                list.UpdateLayout();
                Assert.Contains(list.GetVisualDescendants().OfType<TextBlock>(), b => b.Text?.StartsWith("linked/sample", StringComparison.Ordinal) == true);
                Assert.DoesNotContain(list.GetVisualDescendants().OfType<Button>(), b => b.Content is "New worktree");
                if (action == "prune --dry-run")
                {
                    Assert.Equal("Worktree registry preview · Hermes", list.Title);
                    Assert.DoesNotContain(list.GetVisualDescendants().OfType<Button>(), b => b.Content is "Audit");
                    Click(list.Cancel);
                }
                else if (action == "linked") Click(list.Cancel);
                else
                {
                    if (action == "audit") Frame(list, "worktree-list");
                    Click(ButtonNamed(list, "Audit", 1));
                    var access = await ModalAsync(window);
                    Assert.Equal("Inspect once", access.Accept.Content);
                    Assert.Contains("review", Assert.Single(access.Form.Children.OfType<TextBox>()).Text);
                    Click(action == "audit" ? access.Accept : access.Cancel);
                    if (action == "audit")
                    {
                        var audit = await ModalAsync(window);
                        Assert.Equal("Worktree audit · Hermes", audit.Title);
                        Assert.Contains(audit.Form.Children.OfType<TextBlock>(), b => b.Text?.StartsWith("Changed", StringComparison.Ordinal) == true);
                        Click(audit.Cancel);
                    }
                }
                await sending;
                Assert.Equal(action == "decline" ? "/worktree" : "", chat.Draft);
                Assert.Equal("Edited by a reviewer\n", File.ReadAllText(Path.Join(peer, "report.md")));
                Assert.Empty(window.Host.Store.List());
                chat.Draft = "";
                chat.Workspace = null;
            }
            finally { root.Delete(true); }
        });

    [AvaloniaTheory]
    [InlineData("/worktree prune")]
    [InlineData("/worktree remove linked/sample")]
    [InlineData("/worktree new release --force")]
    [InlineData("/q /worktree new release")]
    [InlineData("/s /worktree audit")]
    [InlineData("/worktree list")]
    public Task DesktopWorktreeRejectsUnsupportedAndQueuedOperationsWithoutModelUse(string command) =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = command;
            await window.SendAsync();
            Assert.True(chat.HasWarning, command);
            Assert.Equal(command, chat.Draft);
            Assert.Empty(chat.LocalQueue);
            Assert.Empty(window.Host.Store.List());
        });
}
