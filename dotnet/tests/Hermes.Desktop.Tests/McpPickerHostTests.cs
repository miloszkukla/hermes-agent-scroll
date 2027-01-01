using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Hermes.Application;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    // Tests the real private claim and profile writer. This alias is never inspected or launched.
    private const string PickerJson = """
        {
          "enabled": true,
          "mcp_servers": {
            "local-notes": {
              "command": "private-fixture-command",
              "args": ["private-fixture-argument"],
              "enabled": false,
              "tools": { "include": "find*", "selected": ["find_notes"] }
            }
          }
        }
        """;

    [AvaloniaTheory]
    [InlineData("approve")]
    [InlineData("decline")]
    [InlineData("drift")]
    [InlineData("settings")]
    [InlineData("pause")]
    public Task DesktopMcpPickerAppliesAReviewedChangeToOnlyTheOpenedProfile(string outcome) =>
        WithWindowAsync(async (window, provider) =>
        {
            var host = window.Host;
            var id = host.CreateInteractiveChat().Id;
            await window.OpenAsync(id);
            var path = Path.Combine(host.Profile.Home, "mcp.json");
            File.WriteAllText(path, PickerJson);
            var baseline = host.Settings;
            Assert.Null(window.McpOpener);
            var (pending, picker) = await OpenPickerAsync(window);
            Assert.True(host.ChatInUse(id));
            Assert.True(VisibleLabel(picker, "local-notes"));
            Assert.True(VisibleLabel(picker, "1 selected"));
            Assert.False(VisibleLabel(picker, "private-fixture"));
            Click(ButtonNamed(picker, "Enable"));
            var review = await ChildEditorAsync(picker, "Review MCP changes");
            string details = PickerReview(review);
            Assert.Contains("local-notes", details);
            Assert.Contains("future turns", details);
            Assert.DoesNotContain("private-fixture", details);
            Assert.Equal(PickerJson, File.ReadAllText(path));
            string expected = PickerJson;
            if (outcome == "approve") expected = PickerJson.Replace("\"enabled\": false", "\"enabled\": true");
            if (outcome == "drift")
            {
                var stamp = File.GetLastWriteTimeUtc(path);
                expected = PickerJson.Replace("private-fixture", "changed-fixture");
                File.WriteAllText(path, expected);
                File.SetLastWriteTimeUtc(path, stamp);
            }
            if (outcome == "settings") host.Profile.Save(host.Settings with { Model = "edited-elsewhere" });
            if (outcome == "pause") host.Pause.Engage("synthetic");
            Click(outcome == "decline" ? review.Cancel : review.Accept);
            await pending.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.Equal(expected, File.ReadAllText(path));
            Assert.False(host.ChatInUse(id));
            Assert.Equal(baseline, host.Settings);
            if (outcome == "approve") Assert.Contains("saved", window.CurrentChat.Warning);
            else Assert.DoesNotContain("choices saved", window.CurrentChat.Warning ?? "");
            Assert.DoesNotContain("fixture-command", window.CurrentChat.Warning ?? "");
            Assert.Empty(host.Store.Messages(id));
            Assert.False(provider.Streaming.Task.IsCompleted);
            if (outcome == "pause") host.Pause.Resume();
        });

    [AvaloniaFact]
    public Task DesktopMcpPickerNoConfigurationIsReadOnlyAndCreatesNoChatOrFile() =>
        WithWindowAsync(async (window, _) =>
        {
            var path = Path.Combine(window.Host.Profile.Home, "mcp.json");
            Assert.False(File.Exists(path));
            var (pending, picker) = await OpenPickerAsync(window);
            Assert.True(VisibleLabel(picker, "No servers configured"));
            Click(picker.Cancel);
            await pending.WaitAsync(Token);
            Assert.False(File.Exists(path));
            Assert.Empty(window.Host.Store.List());
        });

    [AvaloniaTheory]
    [InlineData("repeated")]
    [InlineData("chat")]
    [InlineData("read-only")]
    [InlineData("paused")]
    public Task DesktopMcpPickerCannotOpenWithInvalidConfigurationOrAccess(string error) =>
        WithWindowAsync(async (window, provider) =>
        {
            var host = window.Host;
            var path = Path.Combine(host.Profile.Home, "mcp.json");
            var input = error == "repeated" ? PickerJson.Replace("\"enabled\": false",
                "\"enabled\": false, \"enabled\": true") : PickerJson;
            File.WriteAllText(path, input);
            if (error == "chat") host.Configure(host.Settings with { Access = AccessMode.Chat });
            if (error == "read-only") host.Configure(host.Settings with { Access = AccessMode.ReadOnly });
            if (error == "paused") host.Pause.Engage("synthetic");
            window.CurrentChat.Draft = "/mcp manage";
            await window.SendAsync().WaitAsync(TimeSpan.FromSeconds(10), Token);
            if (error == "paused") host.Pause.Resume();
            Assert.True(window.CurrentChat.HasWarning);
            Assert.DoesNotContain("private-fixture", window.CurrentChat.Warning);
            Assert.Equal(input, File.ReadAllText(path));
            Assert.Empty(window.OwnedWindows);
            Assert.Empty(host.Store.List());
            Assert.False(provider.Streaming.Task.IsCompleted);
        });

    [AvaloniaTheory]
    [InlineData("busy")]
    [InlineData("edit")]
    [InlineData("queue")]
    [InlineData("restored")]
    [InlineData("conflict")]
    [InlineData("indirect")]
    public Task DesktopMcpPickerCannotRunFromAHeldOrIndirectDraft(string blocked) =>
        WithWindowAsync(async (window, provider) =>
        {
            var fixture = new PickerFixture();
            window.McpOpener = fixture.OpenAsync;
            var chat = window.CurrentChat;
            string draft = blocked == "indirect" ? "/q /mcp manage" : "/mcp manage";
            if (blocked == "queue")
            {
                var id = window.Host.CreateInteractiveChat().Id;
                window.Host.Store.EnqueueInput(id, "Wait here", []);
                await window.OpenAsync(id);
                chat = window.CurrentChat;
                Assert.Single(chat.LocalQueue);
            }
            chat.Draft = draft;
            if (blocked == "busy") chat.Busy = true;
            if (blocked == "edit") chat.WorkingElsewhere = true;
            if (blocked == "restored") chat.SavedText = draft;
            if (blocked == "conflict") chat.DraftConflict = true;
            await window.SendAsync().WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.Equal(0, fixture.Opens);
            Assert.Equal(draft, chat.Draft);
            Assert.Empty(window.OwnedWindows);
            Assert.False(provider.Streaming.Task.IsCompleted);
            if (blocked == "queue") Assert.Equal("Wait here", Assert.Single(chat.LocalQueue).Text);
            chat.Busy = chat.WorkingElsewhere = chat.DraftConflict = false;
            chat.Draft = "";
            chat.SavedText = null;
        });
}
