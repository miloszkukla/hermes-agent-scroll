using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Core;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public Task ToolProgressFocusKeepsApprovalDenialUsageAndStoredToolEvents() => WithWindowAsync(async (window, _) =>
    {
        var chat = window.CurrentChat;
        chat.Draft = "/verbose new";
        await window.SendAsync();
        chat.Draft = "/verbose focus on";
        await window.SendAsync();
        Assert.True(window.Chat.FocusSummary.IsVisible);
        Assert.True(DisplayPreferences.Read(window.Host.Profile).FocusView);
        Assert.Empty(window.Host.Store.List());
        chat.Draft = "Write test note";
        var send = window.SendAsync();
        var approval = await ModalAsync(window);
        Assert.Equal("Deny", approval.Cancel.Content);
        Click(approval.Cancel);
        await send;
        Assert.False(File.Exists(Path.Combine(chat.Workspace!, "note.md")));
        var receipt = Assert.Single(chat.Items, item => item.IsTool);
        Assert.True(receipt.IsError);
        Assert.False(receipt.ShowRow);
        Assert.Contains("1 tool line hidden", chat.FocusLabel);
        Frame(window, "focus-view");
        Assert.Equal(FixtureProvider.Reply, chat.Items.Last().Text);
        Assert.True(window.UsageButton.IsVisible);
        Assert.Contains(window.Host.Store.Messages(chat.Id!), m => m.Role == "tool" && m.IsError);
        var saved = window.Host.Store.Messages(chat.Id!).Select(m => m.Sequence).ToArray();
        var usage = chat.Usage;
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        if (window.Chat.Transcript.ContainerFromItem(receipt) is ListBoxItem row)
            Assert.True(!row.IsEffectivelyVisible || row.Bounds.Height <= 1, $"Hidden tool row used {row.Bounds.Height} pixels.");
        chat.Draft = "/verbose focus off";
        await window.SendAsync();
        Assert.Equal(ToolProgressMode.New, chat.Progress.Mode);
        Assert.True(receipt.ShowRow);
        Assert.False(receipt.Expanded);
        Assert.Null(chat.FocusLabel);
        Assert.Equal(usage, chat.Usage);
        Assert.Equal(saved, window.Host.Store.Messages(chat.Id!).Select(m => m.Sequence));
        chat.Draft = "/verbose verbose";
        await window.SendAsync();
        Assert.Contains("write_file · error · ", receipt.ToolLabel);
        Assert.DoesNotContain("note.md", receipt.ToolLabel);
        await UntilAsync(() => window.Chat.GetVisualDescendants().OfType<TextBlock>()
            .Any(b => b.Text == receipt.ToolLabel && b.IsEffectivelyVisible), "The restored tool receipt was not visible.");
    }, host => host.Configure(host.Settings with
    {
        Workspace = Directory.CreateDirectory(Path.Combine(host.Profile.Root, "project")).FullName
    }));

    [AvaloniaFact]
    public Task ToolProgressSurvivesNavigationAndRestoresUnrelatedDrafts() => WithWindowAsync(async (window, _) =>
    {
        var left = window.CurrentChat;
        left.Draft = "First";
        await window.SendAsync();
        await window.SplitAsync();
        var right = window.CurrentChat;
        right.SavedText = "Unsent draft";
        right.Draft = "/VERBOSE FOCUS";
        await window.SendAsync();
        Assert.Equal("Unsent draft", right.Draft);
        Assert.True(left.ShowFocus);
        Assert.True(right.ShowFocus);
        Assert.True(window.Chat.FocusSummary.IsVisible);
        Assert.True(window.OtherPane!.FocusSummary.IsVisible);
        right.SavedText = null;
        right.Draft = "/verbose";
        await window.SendAsync();
        Assert.Equal(ToolProgressMode.New, right.Progress.Mode);
        Assert.False(left.ShowFocus);
        Assert.False(DisplayPreferences.Read(window.Host.Profile).FocusView);
        right.Draft = "/verbose focus on";
        await window.SendAsync();
        await window.SwitchProfileAsync("next");
        Assert.False(window.CurrentChat.ShowFocus);
        Assert.Equal(ToolProgressMode.All, window.CurrentChat.Progress.Mode);
        await window.SwitchProfileAsync("default");
        Assert.True(window.CurrentChat.ShowFocus);
        Assert.Equal(ToolProgressMode.All, window.CurrentChat.Progress.Level);
    });

    [AvaloniaFact]
    public Task ToolProgressFocusKeepsInterruptionAndAVisibleCommittedPartial() => WithWindowAsync(async (window, provider) =>
    {
        var chat = window.CurrentChat;
        Assert.True(chat.ShowFocus);
        chat.Draft = "Pause to cancel";
        var send = window.SendAsync();
        await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        await window.StopAsync();
        await send;
        Assert.Equal("Stopped.", chat.Warning);
        var interrupted = chat.Items.Last();
        Assert.True(interrupted.IsError);
        Assert.True(interrupted.ShowRow);
        Assert.Equal("In progress", interrupted.Text);
        Assert.DoesNotContain("hidden", chat.FocusLabel!);
    }, host => DisplayPreferences.SetFocus(host.Profile, true));

    [AvaloniaFact]
    public Task ToolProgressIgnoresRemoteEditors() => WithGatewayWindowAsync(false, async (window, _, _, _) =>
    {
        var chat = window.CurrentChat;
        chat.Draft = "/verbose focus on";
        await window.SendAsync();
        Assert.Contains("idle private chat", chat.Warning);
        Assert.Empty(window.Host.Store.List());
        Assert.False(chat.ShowFocus);
        Assert.False(DisplayPreferences.Read(window.Host.Profile).FocusView);
        chat.Draft = "";
    });

    [AvaloniaTheory]
    [InlineData("/verbose log", "Use /verbose [off")]
    [InlineData("/verbose focus on extra", "Use /verbose [off")]
    [InlineData("/focus on", "instead of /focus")]
    [InlineData("/q /verbose focus on", "idle chat")]
    [InlineData("/s /verbose all", "idle chat")]
    public Task ToolProgressInvalidCommandsStayOutOfPromptsAndQueues(string text, string expected) =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = text;
            await window.SendAsync();
            Assert.Contains(expected, chat.Warning);
            Assert.Equal(text, chat.Draft);
            Assert.Equal(ToolProgressMode.All, chat.Progress.Mode);
            Assert.Empty(chat.LocalQueue);
            Assert.Empty(window.Host.Store.List());
            chat.Draft = "";
        });

    [AvaloniaFact]
    public Task ToolProgressRechecksRepeatsAtPageBoundariesAndInSearch() => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var id = host.CreateChat("Earlier reads").Id;
        var saved = host.Store.AppendBatch(id, [
            new("user", "Inspect the project"),
            new("assistant", "", [new("a", "read_file", "{}"), new("b", "read_file", """{"path":"private.md"}""")]),
            new("tool", "First", ToolCallId: "a", ToolName: "read_file"),
            new("tool", "Second", ToolCallId: "b", ToolName: "read_file"),
            new("assistant", "Done"),
            .. SavedConversation(78)
        ]);
        await window.OpenAsync(id);
        var chat = window.CurrentChat;
        chat.Draft = "/verbose new";
        await window.SendAsync();
        var second = chat.Items[0];
        Assert.Equal("Second", second.Text);
        Assert.True(second.ShowRow);
        second.Expanded = true;
        chat.Draft = "Unsent follow-up";
        await window.ReadHistoryAsync(chat);
        Assert.Same(second, chat.Items[2]);
        Assert.False(second.ShowRow);
        Assert.False(second.Expanded);
        Assert.Contains("private.md", second.Details);
        Assert.Equal(saved[^1].Sequence, chat.LastSequence);
        chat.ReadWindow(host.Store.HistoryPage(id, oldest: true, limit: 5)!);
        Assert.Equal([true, true, false, true], chat.DisplayedItems.Select(i => i.ShowRow));
        chat.SetProgress(new(ToolProgressMode.Off));
        Assert.Equal([true, false, false, true], chat.DisplayedItems.Select(i => i.ShowRow));
        chat.SetProgress(new(ToolProgressMode.All));
        Assert.All(chat.DisplayedItems, item => Assert.True(item.ShowRow));
        chat.ShowLatest();
        Assert.True(second.ShowRow);
        Assert.False(second.Expanded);
        Assert.Equal("Unsent follow-up", chat.Draft);
        Assert.Equal(saved[^1].Sequence, chat.LastSequence);
    });

    [Fact]
    public void ToolProgressNeverCopiesContentIntoLabelsAndCanReprojectTheSameRows()
    {
        var chat = new ChatViewModel();
        var now = DateTimeOffset.UtcNow;
        chat.SetProgress(new(ToolProgressMode.New));
        chat.Load([
            new("user", "question", Sequence: 1),
            new("assistant", "commentary", [new("a", "mcp__private-key", "private-argument")], Sequence: 2, Timestamp: now),
            new("tool", "private-output", ToolCallId: "a", ToolName: "mcp__private-key", Sequence: 3, Timestamp: now.AddSeconds(1)),
            new("tool", "second", ToolName: "mcp__private-key", Sequence: 4, Timestamp: now.AddSeconds(2)),
            new("assistant", "answer", Sequence: 5)
        ]);
        var items = chat.Items.ToArray();
        Assert.Equal([true, true, true, false, true], items.Select(i => i.ShowRow));
        Assert.Equal("MCP tool", items[2].ToolLabel);
        Assert.Contains("private-argument", items[2].Details);
        Assert.Contains("private-output", items[2].Details);
        chat.SetProgress(new(ToolProgressMode.Off));
        Assert.Equal([true, false, false, false, true], items.Select(i => i.ShowRow));
        chat.SetProgress(new(ToolProgressMode.Verbose));
        Assert.Equal(items, chat.Items);
        Assert.Equal(5, chat.LastSequence);
        Assert.Equal("MCP tool · completed · 1000 ms", items[2].ToolLabel);
        Assert.All(items, item => Assert.True(item.ShowRow));
    }
}
