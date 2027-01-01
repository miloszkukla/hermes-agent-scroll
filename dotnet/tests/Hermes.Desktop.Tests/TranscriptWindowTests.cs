using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hermes.Core;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static ChatMessage[] SavedConversation(int count, string label = "Row") =>
        Enumerable.Range(1, count).Select(i => new ChatMessage(i % 2 == 0 ? "assistant" : "user",
            $"{label} {i} · Comparing notes" + (i % 5 == 0 ? "\n\nA second paragraph.\n\n- One\n- Two" : ""))).ToArray();

    [AvaloniaFact]
    public Task LocalHistoryWindowPrependsWithoutLosingAStreamingReplyOrDraft() => WithWindowAsync(async (window, provider) =>
    {
        var host = window.Host;
        var id = host.CreateChat("Project history").Id;
        var saved = host.Store.AppendBatch(id, SavedConversation(218));
        await window.OpenAsync(id);
        var chat = window.CurrentChat;
        Assert.Equal(80, chat.Items.Count);
        Assert.Equal(saved[^80].Sequence, chat.Items[0].Source.Sequence);
        Assert.True(window.Chat.Earlier.IsEffectivelyVisible);
        chat.Draft = "Pause to read earlier messages";
        var send = window.SendAsync();
        await Task.WhenAny(send, provider.Streaming.Task).WaitAsync(TimeSpan.FromSeconds(15), Token);
        Assert.True(provider.Streaming.Task.IsCompleted, chat.Warning ?? "Expected a standalone turn after a completed pair.");
        await UntilAsync(() => chat.Items.LastOrDefault()?.IsStreaming == true, "No streaming text appeared.");
        var partial = chat.Items[^1];
        var first = chat.Items[0];
        long highWater = chat.LastSequence;
        chat.Draft = "Unsent follow-up";
        await window.ReadHistoryAsync(chat);
        Assert.Equal(162, chat.Items.Count);
        Assert.Same(first, chat.Items[80]);
        Assert.Same(partial, chat.Items[^1]);
        Assert.Equal("In progress", partial.Text);
        Assert.Equal(highWater, chat.LastSequence);
        Assert.Equal("Unsent follow-up", chat.Draft);
        Assert.True(chat.Busy);
        Frame(window, "older-messages");
        provider.Finish.TrySetResult();
        await send;
        Assert.Null(chat.Warning);
        Assert.Equal("Finished", chat.Items[^1].Text);
        Assert.DoesNotContain(chat.Items, item => item.IsStreaming);
        await window.ReadHistoryAsync(chat);
        Assert.False(chat.HasEarlier);
        Assert.Equal(220, chat.Items.Count);
        Assert.Equal(host.Store.Messages(id).Select(m => m.Sequence), chat.Items.Select(row => row.Source.Sequence));
        Assert.Equal("Unsent follow-up", chat.Draft);
    });

    [AvaloniaFact]
    public Task LocalHistoryWindowRestoresTheVisibleRowAndOffsetWhileInsertingOlderItems() => WithWindowAsync(async (window, _) =>
    {
        var chat = window.Host.CreateChat("Scroll position");
        window.Host.Store.AppendBatch(chat.Id, SavedConversation(204));
        await window.OpenAsync(chat.Id);
        var vm = window.CurrentChat;
        var list = window.Chat.Transcript;
        Frame(window, "recent-history");
        var target = vm.Items[6];
        window.Chat.FindItem(target);
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        var container = Assert.IsType<ListBoxItem>(list.ContainerFromItem(target));
        double before = container.TranslatePoint(default, window)!.Value.Y;
        Assert.False(vm.Following);
        await window.ReadHistoryAsync(vm);
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        var moved = Assert.IsType<ListBoxItem>(list.ContainerFromItem(target));
        double after = moved.TranslatePoint(default, window)!.Value.Y;
        Assert.InRange(Math.Abs(after - before), 0, 3);
        Assert.Same(target, vm.Items[86]);
    });

    [AvaloniaFact]
    public Task LocalHistoryWindowSearchNavigatesAnUnloadedMatchWithoutStoppingLiveUpdates() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var id = host.CreateChat("Old decisions").Id;
            var saved = host.Store.AppendBatch(id, SavedConversation(335));
            await window.OpenAsync(id);
            var chat = window.CurrentChat;
            chat.Draft = "Keep this question";
            var live = chat.Items[^1];
            window.FindInChat();
            window.UpdateLayout();
            var query = window.Inspector.GetVisualDescendants().OfType<TextBox>().Single(q => q.Name == "FindQuery");
            query.Text = "row 8 ·";
            Button? Hit() => window.Inspector.GetVisualDescendants().OfType<Button>().FirstOrDefault(b =>
                b.Content is TextBlock label && label.Text?.Contains("Row 8 ·") == true);
            await UntilAsync(() => Hit() != null, "Find in chat did not search earlier pages.");
            Click(Hit()!);
            await UntilAsync(() => chat.ReadingHistory && !chat.LoadingHistory, "Match was not opened.");
            Assert.Equal(saved[7].Sequence, chat.DisplayedItems[0].Source.Sequence);
            Assert.Same(live, chat.Items[^1]);
            Assert.True(chat.HasEarlier && chat.HasLater);
            Frame(window, "history-search");
            var external = host.Store.Append(id, new("assistant", "Answer saved elsewhere"));
            await window.ObservePanesAsync();
            await UntilAsync(() => chat.LastSequence == external.Sequence, "A new result never reached the live transcript.");
            Assert.Equal("Answer saved elsewhere", chat.Items[^1].Text);
            Assert.Equal(saved[7].Sequence, chat.DisplayedItems[0].Source.Sequence);
            await window.ReadHistoryAsync(chat, later: true);
            Assert.Equal(saved[87].Sequence, chat.DisplayedItems[0].Source.Sequence);
            await window.ReadHistoryAsync(chat);
            Assert.Equal(saved[7].Sequence, chat.DisplayedItems[0].Source.Sequence);
            Click(window.Chat.ReturnToLive);
            Assert.False(chat.ReadingHistory);
            Assert.Same(chat.Items, chat.DisplayedItems);
            Assert.Equal(external.Sequence, chat.LastSequence);
            Assert.Equal("Keep this question", chat.Draft);
        });

    [AvaloniaFact]
    public Task LocalHistoryWindowRecoversToolArgumentsAndPreservesBothPanes() => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var id = host.CreateChat("Review history").Id;
        var other = host.CreateChat("A second project").Id;
        host.Store.AppendBatch(other, SavedConversation(144, "Other"));
        host.Store.AppendBatch(id, [
            new("user", "Inspect the project"),
            new("assistant", "", [new("read-call", "read_file", """{"path":"guide.md"}""")]),
            new("tool", "First lines", ToolCallId: "read-call", ToolName: "read_file"),
            .. SavedConversation(79)
        ]);
        await window.OpenAsync(id);
        var chat = window.CurrentChat;
        var receipt = chat.Items[0];
        Assert.Contains("guide.md", receipt.Details);
        receipt.Expanded = true;
        await window.SplitAsync(other);
        var active = window.CurrentChat;
        Assert.NotSame(chat, active);
        Assert.Equal(80, active.Items.Count);
        await window.ReadHistoryAsync(chat);
        Assert.Same(active, window.CurrentChat);
        Assert.Equal(80, active.Items.Count);
        Assert.Same(receipt, chat.Items[1]);
        Assert.True(receipt.Expanded);
        Assert.Contains("guide.md", receipt.Details);
        Assert.DoesNotContain(chat.Items, item => item.Text.Contains("Other"));
        await window.ReadHistoryAsync(active);
        Assert.Equal(144, active.Items.Count);
        Assert.All(active.Items, item => Assert.StartsWith("Other ", item.Text));
    });

    [AvaloniaFact]
    public Task LocalHistoryWindowNeverRetriesAPreviewOrAnOlderSearchMatch() => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var chat = host.CreateChat("Retry from receipt");
        var first = host.Store.Append(chat.Id, new("user", "Old search result"));
        var latest = host.Store.Append(chat.Id, new("user", "Current request"));
        host.Store.AppendBatch(chat.Id, Enumerable.Range(0, 95).Select(i => new ChatMessage("assistant", $"Answer {i}")).ToArray());
        await window.OpenAsync(chat.Id);
        var vm = window.CurrentChat;
        Assert.DoesNotContain(vm.Items, row => row.IsUser);
        await window.LocateMessageAsync(vm, first.Sequence);
        Assert.True(vm.ReadingHistory);
        vm.Draft = "/retry";
        await window.SendAsync();
        Assert.Null(window.CurrentChat.Warning);
        Assert.NotEqual(chat.Id, window.CurrentChat.Id);
        Assert.Equal(latest.Content, window.CurrentChat.Items.Last(item => item.IsUser).Text);
        Assert.Equal(97, host.Store.Messages(chat.Id).Count);
    });

    [AvaloniaFact]
    public Task LocalHistoryWindowPanelsReadCodeAndSourcesOutsideTheVisiblePage() => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var id = host.CreateChat("Project references").Id;
        host.Store.AppendBatch(id, [
            new("user", "Find the build settings"),
            new("assistant", "~~~cs\nvar buildNumber = 31;\n~~~"),
            new("tool", """
                {"results":[{"url":"https://docs.example.test/build","title":"Archived handbook","content":"Saved locally."}]}
                """, ToolName: "web_extract"),
            .. SavedConversation(210)
        ]);
        await window.OpenAsync(id);
        var chat = window.CurrentChat;
        Assert.Equal(80, chat.Items.Count);
        Assert.DoesNotContain(chat.Items, item => item.Text.Contains("buildNumber") || item.IsTool);
        bool Has(string value)
        {
            window.UpdateLayout();
            return window.Inspector.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text?.Contains(value) == true);
        }
        await window.ArtifactsAsync();
        Assert.True(Has("buildNumber"));
        await window.SourcesAsync();
        Assert.True(Has("Archived handbook"));
        Assert.Equal(80, chat.Items.Count);
        Assert.False(chat.ReadingHistory);
    });

    [AvaloniaFact]
    public Task LocalHistoryWindowLargeAttachmentUsesExplicitLoadBeforeEditing() => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var chat = host.CreateChat("Large attachment");
        var attachment = new ChatAttachment("large.md", "text/plain", new string('A', 3 * 1024 * 1024));
        host.Store.Append(chat.Id, new("user", "Document", Attachments: [attachment]));
        await window.OpenAsync(chat.Id);
        var vm = window.CurrentChat;
        var row = Assert.Single(vm.Items);
        Assert.True(row.Preview && row.CanLoadFull);
        Assert.False(row.CanEdit || row.HasActions);
        Assert.Null(row.Source.Attachments);
        await window.LoadMessageAsync(vm, row);
        var full = Assert.Single(vm.Items);
        Assert.False(full.Preview);
        Assert.True(full.CanEdit);
        Assert.Equal(attachment, Assert.Single(full.Source.Attachments!));
    });
}
