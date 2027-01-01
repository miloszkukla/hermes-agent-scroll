using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Hermes.Starmap;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    internal async Task JourneyAsync()
    {
        if (_gateway != null) throw new InvalidOperationException("Return to this device to explore a local Star Map.");
        var host = _host;
        var map = new StarMapWindow
        {
            LoadGraph = (memory, token) => host.Journey(memory, token),
            MaxWidth = Math.Max(600, Bounds.Width - 36),
            MaxHeight = Math.Max(450, Bounds.Height - 36)
        };
        using var reg = _lifetime.Token.Register(() => Dispatcher.UIThread.Post(() => { if (map.IsVisible) map.Close(); }));
        await map.ShowDialog(this);
        if (_host != host || _gateway != null || _closing || map.OpenNode is not { } node) return;
        if (node.Kind == "memory") await MemoryAsync();
        else if (host.Library.Skills.List().FirstOrDefault(s => s.Name == node.Id) is { } skill)
            await SkillEditorAsync(skill);
        else throw new InvalidOperationException("This skill is no longer available.");
    }
}

public sealed record StarEntry(StarmapNode Node)
{
    public string Label => Node.Label;
    public bool Memory => Node.Kind == "memory";
    public string Caption => Memory ? Node.MemorySource == "profile" ? "ABOUT YOU" : "AGENT NOTES" :
        Node.Category.ToUpperInvariant() + (Node.UseCount == 0 ? "" : $"   ·   {Node.UseCount:N0}×");
    public IBrush Ink => Memory ? StarField.MemoryInk : StarField.SkillInk;
}

public sealed partial class StarMapWindow : Window
{
    internal Func<bool, CancellationToken, StarmapGraph>? LoadGraph { get; init; }
    internal StarmapNode? OpenNode { get; private set; }
    internal StarLayout? Layout { get; private set; }
    private StarmapGraph? _graph;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly Stopwatch _clock = new();
    private double _from;
    private bool _sync;
    private bool _ticking;
    private CancellationTokenSource? _load;
    private StarEntry[] _all = [];
    private StarEntry[] _visible = [];
    private HashSet<string>? _filter;
    private string? _selected;

    public StarMapWindow()
    {
        InitializeComponent();
        Opened += (_, _) => Reload();
        Closed += (_, _) =>
        {
            Pause();
            _load?.Cancel();
            _load = null;
        };
        SizeChanged += (_, _) =>
        {
            Index.Width = Math.Clamp(Bounds.Width * .29, 195, 290);
            Query.PlaceholderText = Index.Width < 240 ? "Search the map" : "Search by name or category";
            Details.MaxHeight = Bounds.Height < 560 ? 102 : 205;
            When.IsVisible = Bounds.Width >= 805;
        };
        ShowMemory.IsCheckedChanged += (_, _) => Reload();
        RefreshGraph.Click += (_, _) => Reload();
        Query.TextChanged += (_, _) => Filter();
        Map.Picked = id => Select(id);
        Entries.SelectionChanged += (_, _) =>
        {
            if (!_sync && Entries.SelectedItem is StarEntry item) Select(item.Node.Id);
        };
        Timeline.ValueChanged += (_, _) =>
        {
            if (!_ticking) Pause();
            UpdateMap();
        };
        _timer.Tick += (_, _) =>
        {
            _ticking = true;
            Timeline.Value = Math.Min(1, _from + _clock.Elapsed.TotalSeconds / 12d);
            _ticking = false;
            if (Timeline.Value >= 1) Pause();
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
            else if (e.Key == Key.Space && (Map.IsFocused || Entries.IsFocused)) Play(this, e);
            else return;
            e.Handled = true;
        };
    }

    private async void Reload()
    {
        Pause();
        _load?.Cancel();
        using var load = new CancellationTokenSource();
        _load = load;
        bool memory = ShowMemory.IsChecked == true;
        _graph = null;
        Layout = null;
        Map.Present(null);
        Chart.Update(null, 0);
        _visible = _all = [];
        _filter = null;
        Entries.ItemsSource = null;
        Selection.IsVisible = false;
        Details.Children.Clear();
        _selected = null;
        Summary.Text = "LOADING LOCAL SKILLS";
        Count.Text = "";
        EmptyCard.IsVisible = false;
        Playback.IsEnabled = Timeline.IsEnabled = false;
        try
        {
            if (LoadGraph == null) return;
            var (graph, layout) = await Task.Run(() =>
            {
                var snapshot = LoadGraph(memory, load.Token);
                return (snapshot, new StarLayout(snapshot));
            }, load.Token);
            if (load != _load || load.IsCancellationRequested) return;
            _graph = graph;
            Layout = layout;
            _all = layout.Stars.Reverse().Select(s => new StarEntry(s.Node)).ToArray();
            Map.Present(layout);
            Timeline.Value = 1;
            Playback.IsEnabled = Timeline.IsEnabled = _all.Length > 0;
            Summary.Text = $"{graph.Stats.LearnedSkills:N0} SKILLS   ·   " +
                (memory ? $"{graph.Stats.MemoryNodes:N0} MEMORIES" : "MEMORY HIDDEN") +
                $"   ·   {graph.Edges.Count:N0} LINKS" + (graph.Stats.Truncated ? "   ·   LIMITED" : "");
            Filter();
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (load != _load) return;
            Summary.Text = "COULD NOT OPEN THIS MAP";
            EmptyTitle.Text = "Unable to load this profile";
            EmptyHint.Text = Ui.Error(ex);
            EmptyCard.IsVisible = true;
        }
        finally { if (_load == load) _load = null; }
    }

    private void Filter()
    {
        var query = Query.Text?.Trim() ?? "";
        bool Match(string field) => field.Contains(query, StringComparison.OrdinalIgnoreCase);
        _filter = query.Length == 0 ? null : _all.Where(s => Match(s.Label) || Match(s.Node.Category) || Match(s.Caption))
            .Select(s => s.Node.Id).ToHashSet(StringComparer.Ordinal);
        UpdateMap();
    }

    private void UpdateMap()
    {
        if (Layout is not { } layout) return;
        var time = Timeline.Value;
        Map.Reveal(time, _filter);
        Chart.Update(layout, time);
        When.Text = layout.CursorLabel(time);
        var reached = layout.Stars.Where(s => s.Time <= time).Select(s => s.Node.Id).ToHashSet(StringComparer.Ordinal);
        var matches = _all.Where(s => reached.Contains(s.Node.Id) && (_filter?.Contains(s.Node.Id) ?? true)).ToArray();
        Count.Text = matches.Length == 1 ? "1 ENTRY" : $"{matches.Length} ENTRIES";
        if (!matches.SequenceEqual(_visible))
        {
            _visible = matches;
            _sync = true;
            Entries.ItemsSource = _visible;
            _sync = false;
            Select(_selected, false);
        }
        EmptyCard.IsVisible = _all.Length == 0 || _filter is { Count: 0 };
        EmptyTitle.Text = _all.Length == 0 ? "Your map starts here" : "No matching entries";
        EmptyHint.Text = _all.Length == 0
            ? "Use a skill in a chat or save one from a review. Choose Show memory to include your local notes."
            : "Try another name or category.";
    }

    private void Select(string? id, bool scroll = true)
    {
        var entry = _visible.FirstOrDefault(e => e.Node.Id == id);
        _selected = entry?.Node.Id;
        _sync = true;
        Entries.SelectedItem = entry;
        if (scroll && entry != null) Entries.ScrollIntoView(entry);
        _sync = false;
        Map.SelectNode(_selected, scroll);
        Details.Children.Clear();
        Selection.IsVisible = entry != null;
        if (entry == null || _graph == null || Layout == null) return;
        var node = entry.Node;
        Details.Children.Add(Ui.Label(node.Label, "section"));
        if (node.Timestamp is { } instant)
        {
            var date = DateTimeOffset.FromUnixTimeSeconds(instant).UtcDateTime.ToString("d MMM yyyy");
            string activity = node.DateSource switch
            {
                "last_used_at" => "Last used",
                "last_viewed_at" => "Last viewed",
                "last_patched_at" => "Last edited",
                "file_modified" => "File modified",
                "created_at" => "Created",
                _ => "Activity"
            };
            Details.Children.Add(Ui.Label(activity + "   ·   " + date + " UTC", "muted"));
        }
        if (entry.Memory)
        {
            var card = _graph.Memory.FirstOrDefault(m => m.Id == node.Id);
            if (card != null) Details.Children.Add(Ui.Label(card.Body));
        }
        else
        {
            var origin = node.Source == "bundled" ? "Bundled skill" : node.CreatedBy == "agent" ? "Agent skill" : "Profile skill";
            Details.Children.Add(Ui.Label(origin + $"  ·  {node.UseCount:N0} " + (node.UseCount == 1 ? "use" : "uses"), "muted"));
        }
        Details.Children.Add(Ui.Button(entry.Memory ? "Open memory" : "View skill", (_, _) =>
        {
            OpenNode = node;
            Close();
        }, "outline"));
        var related = Layout.Links.Where(l => l.From.Node.Id == node.Id || l.To.Node.Id == node.Id)
            .Select(l => l.From.Node.Id == node.Id ? l.To.Node.Id : l.From.Node.Id).Distinct().ToHashSet();
        var peers = _visible.Where(s => related.Contains(s.Node.Id)).ToList();
        if (peers.Count > 0) Details.Children.Add(Ui.Label($"{peers.Count} LINKED", "signal"));
        foreach (var other in peers.Take(20))
        {
            var link = Ui.Button(other.Label, (_, _) => Select(other.Node.Id), "flat");
            link.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
            link.HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Left;
            link.Content = new TextBlock { Text = other.Label, TextTrimming = TextTrimming.CharacterEllipsis };
            Details.Children.Add(link);
        }
    }

    private void Play(object? sender, RoutedEventArgs e)
    {
        if (_timer.IsEnabled) { Pause(); return; }
        if (!Playback.IsEnabled) return;
        if (Timeline.Value >= 1) Timeline.Value = 0;
        _from = Timeline.Value;
        _clock.Restart();
        Playback.Content = "Pause";
        _timer.Start();
    }

    private void Pause()
    {
        _timer.Stop();
        _clock.Stop();
        Playback.Content = "Play";
    }

    private void Dismiss(object? sender, RoutedEventArgs e) => Close();
    private void ZoomIn(object? sender, RoutedEventArgs e) => Map.ChangeZoom(1.3);
    private void ZoomOut(object? sender, RoutedEventArgs e) => Map.ChangeZoom(1 / 1.3);
    private void Recenter(object? sender, RoutedEventArgs e) => Map.Fit();
}
