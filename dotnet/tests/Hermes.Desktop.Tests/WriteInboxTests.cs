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
    private static async Task StageNotesAsync(MainWindow window, FixtureProvider provider, string target, string content)
    {
        provider.NextAction = new(Guid.NewGuid().ToString("N"), "memory",
            JsonSerializer.Serialize(new { target, action = "add", content }));
        window.CurrentChat.Draft = "Remember the release process";
        await window.SendAsync().WaitAsync(TimeSpan.FromSeconds(30), Token);
        Assert.False(window.CurrentChat.Busy);
    }

    [AvaloniaTheory]
    [InlineData("/q /memory approval on")]
    [InlineData("/q add /skills pending")]
    [InlineData("/q edit 1 /memory approve all")]
    [InlineData("/s /skills reject all")]
    public Task DesktopWritesCannotBeForwardedThroughQueuesOrSteering(string command) =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = command;
            await window.SendAsync();
            Assert.Contains("Nothing was queued or sent", chat.Warning);
            Assert.Empty(chat.Items);
            Assert.Empty(chat.LocalQueue);
            Assert.Equal(command, chat.Draft);
            Assert.False(window.Host.GetWriteMode("memory").Enabled);
        });

    [AvaloniaTheory]
    [InlineData("skills")]
    [InlineData("memory")]
    public Task DesktopWritesKeepModeChangesSeparateFromEditingAndPreserveAttachments(string area) =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var chat = window.CurrentChat;
            chat.Files.Add(DraftImage);
            string command = $"/{area} approval on";
            chat.Draft = command;
            var declined = window.SendAsync();
            var modal = await ModalAsync(window);
            Assert.Equal("Review proposals later? · Hermes", modal.Title);
            Assert.False(host.GetWriteMode(area).Enabled);
            Click(modal.Cancel);
            await declined;
            Assert.Equal(command, chat.Draft);
            Assert.False(host.GetWriteMode(area).Enabled);
            var confirm = window.SendAsync();
            Click((await ModalAsync(window)).Accept);
            await confirm;
            Assert.True(host.GetWriteMode(area).Enabled);
            Assert.Empty(chat.Draft);
            Assert.Empty(chat.Items);
            Assert.Empty(host.Store.List());
            Assert.Same(DraftImage, Assert.Single(chat.Files));
            chat.Files.Clear();
            chat.Draft = $"/{area} mode off";
            var stale = window.SendAsync();
            var dialog = await ModalAsync(window);
            using var other = new AgentHost(host.Profile);
            var changed = other.SetWriteMode(other.GetWriteMode(area), false);
            other.SetWriteMode(changed, true);
            Click(dialog.Accept);
            await stale;
            Assert.True(chat.HasWarning);
            Assert.True(host.GetWriteMode(area).Enabled);
            Assert.Equal($"/{area} mode off", chat.Draft);
            Assert.Empty(host.PendingWrites(area));
        });

    [AvaloniaFact]
    public Task DesktopWritesPendingListRequiresASeparateExactReviewAndShowsTheReceipt() =>
        WithWindowAsync(async (window, provider) =>
        {
            var host = window.Host;
            var chat = window.CurrentChat;
            host.SetWriteMode(host.GetWriteMode("memory"), true);
            const string note = "Publish the release notes before tagging a build.";
            await StageNotesAsync(window, provider, "memory", note);
            int messages = chat.Items.Count;
            var item = Assert.Single(host.PendingWrites("memory"));
            Assert.Empty(host.Library.Memory.Read("memory"));
            chat.Draft = "/memory pending";
            var list = window.SendAsync();
            var sheet = await ModalAsync(window);
            Assert.Equal("Memory proposals · Hermes", sheet.Title);
            var review = ButtonNamed(sheet, "Review");
            Assert.DoesNotContain(sheet.GetVisualDescendants().OfType<TextBlock>(), block => block.Text?.Contains(note) == true);
            Frame(sheet, "memory-inbox");
            Click(review);
            var detail = await ModalAsync(window);
            Assert.Equal("Apply change", detail.Accept.Content);
            Assert.Equal("Review memory proposal · Hermes", detail.Title);
            var text = Assert.Single(detail.Form.Children.OfType<TextBox>());
            Assert.True(text.IsReadOnly);
            Assert.Contains("memories/MEMORY.md", text.Text);
            Assert.Contains("Before · absent", text.Text);
            Assert.Contains(note, text.Text);
            Assert.Empty(host.Library.Memory.Read("memory"));
            Frame(detail, "memory-proposal");
            Click(detail.Accept);
            var result = await ModalAsync(window);
            Assert.Equal("Memory proposals · Hermes", result.Title);
            Assert.Contains(result.Form.Children.OfType<TextBlock>(), block => block.Text!.StartsWith("Applied the reviewed", StringComparison.Ordinal));
            Click(result.Cancel);
            await list;
            Assert.False(chat.HasWarning);
            Assert.Empty(chat.Draft);
            Assert.Empty(host.PendingWrites("memory"));
            Assert.Equal(note, Assert.Single(host.Library.Memory.Read("memory")));
            Assert.Equal(messages, chat.Items.Count);
            Assert.Throws<InvalidOperationException>(() => host.ReviewWrite("memory", item.Id));
        });

    [AvaloniaFact]
    public Task DesktopWritesDoNotApplyADecisionSupersededInAnotherClient() =>
        WithWindowAsync(async (window, provider) =>
        {
            var host = window.Host;
            host.SetWriteMode(host.GetWriteMode("memory"), true);
            await StageNotesAsync(window, provider, "user", "Prefer metric units.");
            var id = Assert.Single(host.PendingWrites("memory")).Id;
            var chat = window.CurrentChat;
            chat.Draft = "/memory approve " + id;
            var submit = window.SendAsync();
            var review = await ModalAsync(window);
            using var other = new AgentHost(host.Profile);
            var decision = other.ReviewWrite("memory", id);
            Assert.Equal(WriteStatus.Rejected, await other.DecideWriteAsync(decision, false, Token));
            Click(review.Accept);
            await submit;
            Assert.True(chat.HasWarning);
            Assert.Empty(host.Library.Memory.Read("user"));
            Assert.Equal("/memory approve " + id, chat.Draft);
            Assert.Empty(host.PendingWrites("memory"));
        });

    [AvaloniaFact]
    public Task DesktopWritesBulkDecisionStopsAtCancel() =>
        WithWindowAsync(async (window, provider) =>
        {
            var host = window.Host;
            host.SetWriteMode(host.GetWriteMode("memory"), true);
            await StageNotesAsync(window, provider, "user", "Prefer metric units.");
            await StageNotesAsync(window, provider, "memory", "Release day is Wednesday.");
            var before = host.PendingWrites("memory");
            Assert.Equal(2, before.Count);
            var chat = window.CurrentChat;
            chat.Draft = "/memory reject all";
            var submit = window.SendAsync();
            var first = await ModalAsync(window);
            Assert.Equal("Reject", first.Accept.Content);
            Click(first.Accept);
            var second = await ModalAsync(window);
            Assert.Equal(before[1], Assert.Single(host.PendingWrites("memory")));
            Click(second.Cancel);
            await submit;
            Assert.Equal(before[1], Assert.Single(host.PendingWrites("memory")));
            Assert.Empty(host.Library.Memory.Read("memory"));
            Assert.Empty(host.Library.Memory.Read("user"));
        });

    [AvaloniaFact]
    public Task DesktopWritesSkillDiffIsReadOnlyAndApprovalRequiresAFreshReview() =>
        WithWindowAsync(async (window, provider) =>
        {
            var host = window.Host;
            var chat = window.CurrentChat;
            host.SetWriteMode(host.GetWriteMode("skills"), true);
            const string name = "release-check";
            string content = SkillCatalog.Template(name, "Check the release.", "Check the release notes and compare tags.");
            provider.NextAction = new("create", "skill_manage", JsonSerializer.Serialize(new { action = "create", name, content }));
            chat.Draft = "Create a release checklist";
            await window.SendAsync().WaitAsync(TimeSpan.FromSeconds(30), Token);
            var item = Assert.Single(host.PendingWrites("skills"));
            chat.Draft = "/skills diff " + item.Id;
            var diff = window.SendAsync();
            var preview = await ModalAsync(window);
            Assert.False(preview.Accept.IsVisible);
            Assert.Contains("skills/release-check/SKILL.md", Assert.Single(preview.Form.Children.OfType<TextBox>()).Text);
            Click(preview.Cancel);
            await diff;
            Assert.DoesNotContain(host.Library.Skills.List(), skill => skill.Name == name);
            chat.Draft = "/skills apply " + item.Id;
            var apply = window.SendAsync();
            var review = await ModalAsync(window);
            Assert.Equal("Apply change", review.Accept.Content);
            Click(review.Accept);
            await apply;
            Assert.Empty(host.PendingWrites("skills"));
            Assert.Contains(host.Library.Skills.List(), skill => skill.Name == name);
        });
}
