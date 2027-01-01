using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Hermes.Desktop.Views;
using Hermes.Starmap;
using Hermes.Tools;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static StarmapGraph LearningFixture()
    {
        string[] labels = ["read-docs", "plan-a-release", "compare-branches", "write-tests", "organize-notes",
            "desktop-ui", "log-triage", "run-build", "trace-layout", "review-patch", "publish", "map-routes",
            "meeting-summary", "test-grid", "field-notes", "restore-data", "update-docs", "weekly-review",
            "verify-source", "shell-tips", "copy-edit", "group-chats", "measure-startup", "ship-app"];
        var nodes = new List<StarmapNode>();
        var memory = new List<StarmapMemoryCard>();
        var edges = new List<StarmapEdge>();
        string[] categories = ["Engineering", "Writing", "Planning", "Research"];
        var start = new DateTimeOffset(2026, 8, 1, 0, 0, 0, TimeSpan.Zero);
        for (int i = 0; i < labels.Length; i++)
        {
            long date = start.AddDays(i * 5).ToUnixTimeSeconds();
            var name = labels[i];
            nodes.Add(new(name, name, "skill", categories[i % 4], date, (i * 13 + 3) % 18, "active",
                i % 2 == 0 ? "agent" : "learn", i == 7, null, "last_used_at"));
            if (i > 0) edges.Add(new(labels[i / 2], name));
            if (i % 5 == 4)
            {
                string key = "memory-" + i;
                string title = "Notes on " + name;
                memory.Add(new(key, "memory", date, title, "Project notes for the next desktop review.", ""));
                nodes.Add(new(key, title, "memory", "memory", date, 0, "active", "memory", false, "memory", "file_modified"));
                edges.Add(new(name, key));
            }
        }
        return new(nodes, edges, [], memory, new(labels.Length, labels.Length - 1, memory.Count, memory.Count,
            labels.Length, 12, 4, labels.Length, false, 1, 0));
    }

    [AvaloniaFact]
    public Task JourneyShowsLearningAndMemoryByExplicitRequest() => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        string guide = SkillCatalog.Template("review-docs", "Improve the field guide.", "Check the index and headings.");
        await host.Library.Skills.SaveAsync("review-docs", guide, "writing", Token);
        await host.Library.Memory.UpdateAsync("user", [new("add", "Prefers a short field guide.")], Token);
        Assert.Equal(0, Assert.Single(host.Journey(token: Token).Nodes).UseCount);
        window.CurrentChat.Draft = "/review-docs Inspect my guide";
        await window.SendAsync();
        Assert.Null(window.CurrentChat.Warning);
        Assert.Equal("review-docs", Assert.Single(host.Journey(token: Token).Nodes).Id);
        Assert.Equal(1, Assert.Single(host.Journey(token: Token).Nodes).UseCount);
        window.CurrentChat.Draft = "/journey";
        var running = window.SendAsync();
        await UntilAsync(() => window.OwnedWindows.OfType<StarMapWindow>().Any(), "Map never opened.");
        var map = Assert.Single(window.OwnedWindows.OfType<StarMapWindow>());
        try
        {
            await UntilAsync(() => map.Layout != null, "Map did not load skills.");
            Assert.Equal(1, map.Entries.ItemCount);
            Assert.False(map.ShowMemory.IsChecked);
            map.ShowMemory.IsChecked = true;
            await UntilAsync(() => map.Entries.ItemCount == 2, "Memory was not loaded.");
            map.Entries.SelectedItem = map.Entries.Items.Cast<StarEntry>().Single(s => s.Memory);
            Assert.True(map.Selection.IsVisible);
            Assert.Contains(map.Details.Children.OfType<TextBlock>(), t => t.Text == "Prefers a short field guide.");
            map.ShowMemory.IsChecked = false;
            Assert.False(map.Selection.IsVisible);
            Assert.Empty(map.Details.Children);
            await UntilAsync(() => map.Entries.ItemCount == 1, "Memory was not cleared.");
            Assert.All(map.Entries.Items.Cast<StarEntry>(), item => Assert.False(item.Memory));
        }
        finally { map.Close(); }
        await running;
        Assert.Single(host.Store.List());
        Assert.Empty(window.CurrentChat.Draft);
    });

    [AvaloniaFact]
    public Task StarMapTimelineHitSelectionZoomPlaybackAndFilterAgree() => WithWindowAsync(async (window, _) =>
    {
        var graph = LearningFixture();
        var map = new StarMapWindow { LoadGraph = (_, _) => graph };
        var task = map.ShowDialog(window);
        try
        {
            map.ShowMemory.IsChecked = true;
            await UntilAsync(() => map.Layout != null, "Fixture map never opened.");
            var layout = map.Layout!;
            Assert.True(layout.Dated);
            Assert.Equal(graph.Nodes.Count, map.Entries.ItemCount);
            Assert.Equal(graph.Edges.Count, layout.Links.Length);
            Assert.Equal(graph.Nodes.Count, layout.Histogram.Sum(b => b.Skills + b.Memories));
            Assert.Equal(layout.Stars, new StarLayout(graph).Stars);
            Assert.All(layout.Stars, s => Assert.InRange(((Vector)s.Location).Length, 0, 1.02));
            Frame(map, "star-map");
            map.Timeline.Value = .5;
            Assert.Equal(layout.Stars.Count(s => s.Time <= .5), map.Entries.ItemCount);
            map.Timeline.Value = 1;
            var target = layout.Stars.First(s => s.Node.Label == "desktop-ui");
            var point = map.Map.TranslatePoint(map.Map.Project(target), map)!.Value;
            map.MouseMove(point);
            map.MouseDown(point, MouseButton.Left);
            map.MouseUp(point, MouseButton.Left);
            Assert.Equal("desktop-ui", map.Map.Selected);
            Assert.True(map.Selection.IsVisible);
            Frame(map, "star-links");
            map.Map.Focus();
            map.KeyPress(Key.OemPlus, RawInputModifiers.None, PhysicalKey.Equal, "+");
            Assert.True(map.Map.Zoom > 1);
            map.KeyPressQwerty(PhysicalKey.Home, RawInputModifiers.None);
            Assert.Equal(1, map.Map.Zoom);
            map.Query.Text = "field-notes";
            await UntilAsync(() => map.Entries.ItemCount == 2, "Filter did not find the matching skill and memory.");
            Assert.Null(map.Map.Selected);
            map.Query.Text = "";
            Click(map.Playback);
            Assert.Equal("Pause", map.Playback.Content);
            await UntilAsync(() => map.Timeline.Value > 0 && map.Timeline.Value < .75, "Playback cursor did not move.");
            Click(map.Playback);
            Assert.Equal("Play", map.Playback.Content);
            map.Timeline.Value = 1;
            map.Width = 630;
            map.Height = 470;
            Frame(map, "star-narrow");
        }
        finally { map.Close(); }
        await task;
    });

    [AvaloniaFact]
    public Task StarMapDoesNotPopulateAProfileWithInventedEntries() => WithWindowAsync(async (window, _) =>
    {
        var running = window.JourneyAsync();
        var map = Assert.Single(window.OwnedWindows.OfType<StarMapWindow>());
        try
        {
            await UntilAsync(() => map.EmptyCard.IsVisible, "Empty map instructions missing.");
            Assert.False(map.Playback.IsEnabled);
            Assert.Empty(map.Entries.Items);
            Frame(map, "star-empty");
        }
        finally { map.Close(); }
        await running;
        Assert.Empty(window.Host.Store.List());
    });
}
