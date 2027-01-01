using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Core;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaTheory]
    [InlineData("/status", "Session status", 680)]
    [InlineData("/usage", "Chat usage", 440)]
    public Task SessionReportIsReadOnlyAndNeverCombinesOtherConversations(string command, string title, int width) =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var store = host.Store;
            var selected = host.CreateChat("Hidden conversation title");
            var other = host.CreateChat("Unrelated user");
            store.AddUsage(other.Id, 7351, 52, "another-model");
            store.AddUsage(selected.Id, 1000, 100, "ordinary", 500);
            store.AddTierUsage(selected.Id, "faster", new TokenUsage(200, 20, 10)
            {
                Tier = new("priority", null, true)
            });
            File.WriteAllText(UsagePricing.FilePath(host.Profile),
                """{"models":{"ordinary":{"input":10,"output":100,"cache_read":10}}}""");
            await window.OpenAsync(selected.Id);
            var prior = store.Get(selected.Id);
            window.CurrentChat.Draft = command;
            var reading = window.SendAsync();
            var sheet = await ModalAsync(window);
            sheet.Width = width;
            Frame(sheet, command == "/status" ? "session-status" : "session-usage-compact");
            var lines = UsageLines(sheet);
            Assert.Equal(title + " · Hermes", sheet.Title);
            Assert.Contains("CURRENT CHAT", lines);
            Assert.Contains("Context estimate", lines);
            Assert.Contains($"{1320:N0} tokens", lines);
            Assert.Contains($"{510:N0}", lines);
            Assert.Contains("~$0.02 · partial", lines);
            Assert.Contains(lines, line => line.Contains("2 recorded requests"));
            Assert.Contains(lines, line => line.Contains("Unknown or incomplete usage"));
            Assert.Contains(lines, line => line.Contains("Provider limits"));
            Assert.Contains("Service tiers", lines);
            Assert.DoesNotContain("PROFILE TOTALS", lines);
            Assert.Empty(sheet.Form.GetVisualDescendants().OfType<ComboBox>());
            string visible = string.Join('\n', lines.Concat(sheet.GetVisualDescendants().OfType<Control>()
                .SelectMany(c => new[] { AutomationProperties.GetName(c), ToolTip.GetTip(c)?.ToString() })));
            foreach (string value in new[] { other.Title, other.Id, selected.Title, "another-model", host.Profile.Home })
                Assert.DoesNotContain(value, visible);
            Click(ButtonNamed(sheet, "Context details"));
            var context = await ModalAsync(window);
            Assert.Equal("Context window · Hermes", context.Title);
            Assert.Contains(UsageLines(context), text => text.Contains("active summaries"));
            Assert.DoesNotContain(context.Actions.Children.OfType<Button>(), b => b.Content as string == "Compress context");
            Click(context.Cancel);
            await reading;
            Assert.Equal(prior, store.Get(selected.Id));
            Assert.Empty(store.Messages(selected.Id));
            Assert.Equal(3, store.Usage().Requests);
        }, observed: _ => throw new InvalidOperationException("Unexpected provider creation."));

    [AvaloniaTheory]
    [InlineData("/ctx all")]
    [InlineData("/context all")]
    public Task SessionReportExpandedContextShowsCompressionAndPreservesCompactedHistory(string command) =>
        WithWindowAsync(async (window, _) =>
        {
            var store = window.Host.Store;
            var chat = window.Host.CreateChat("Before compression");
            store.Append(chat.Id, new("user", "hidden question"));
            var answer = store.Append(chat.Id, new("assistant", "hidden answer"));
            store.Append(chat.Id, new("user", "recent question"));
            store.Append(chat.Id, new("assistant", "recent answer"));
            store.Compact(chat.Id, answer.Sequence, new("user", "hidden summary"));
            await window.OpenAsync(chat.Id);
            var before = store.ActiveMessages(chat.Id);
            window.CurrentChat.Draft = command;
            var reading = window.SendAsync();
            var context = await ModalAsync(window);
            Frame(context, "session-context-expanded");
            var lines = UsageLines(context);
            Assert.Contains(lines, line => line.Contains("1 active summary") && line.Contains("2 messages covered by summaries"));
            Assert.DoesNotContain(lines, line => line.Contains("hidden") || line.Contains("recent"));
            var expanders = context.Form.GetVisualDescendants().OfType<Expander>().ToArray();
            Assert.NotEmpty(expanders);
            Assert.All(expanders, expander => Assert.True(expander.IsExpanded));
            Assert.DoesNotContain(context.Actions.Children.OfType<Button>(), b => b.Content as string == "Compress context");
            Click(context.Cancel);
            await reading;
            Assert.Equal(before, store.ActiveMessages(chat.Id));
        });

    [AvaloniaFact]
    public Task SessionReportEmptyViewLeavesTheDraftAndProfileAlone() => WithWindowAsync(async (window, _) =>
    {
        window.CurrentChat.Draft = "Unsent personal details";
        var reading = window.SessionReportAsync();
        var report = await ModalAsync(window);
        Assert.Contains(UsageLines(report), text => text.Contains("No usage recorded"));
        Assert.DoesNotContain(UsageLines(report), text => text.Contains("personal details"));
        Click(report.Cancel);
        await reading;
        Assert.Equal("Unsent personal details", window.CurrentChat.Draft);
        Assert.Empty(window.Host.Store.List());
        var profile = window.UsageAsync();
        var overview = await ModalAsync(window);
        Assert.Contains("PROFILE TOTALS", UsageLines(overview));
        Assert.DoesNotContain("CURRENT CHAT", UsageLines(overview));
        Click(overview.Cancel);
        await profile;
    });
}
