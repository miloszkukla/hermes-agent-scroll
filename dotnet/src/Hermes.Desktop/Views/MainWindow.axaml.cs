using System.Collections.Concurrent;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Hermes.Application;
using Hermes.Core;
using Hermes.Desktop.ViewModels;
using Hermes.Gateway;
using Hermes.Storage;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow : Window
{
    private AgentHost _host;
    private readonly Dictionary<string, ChatViewModel> _open = [];
    private readonly HashSet<Task> _tasks = [];
    private readonly DispatcherTimer _draftTimer = new() { Interval = TimeSpan.FromMilliseconds(450) };
    private readonly DispatcherTimer _queryTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly SemaphoreSlim _questions = new(1, 1);
    private CancellationTokenSource _lifetime = new();
    private GatewayClient? _gateway;
    private ChatViewModel _current = new();
    private ChatViewModel? _fresh;
    private Bitmap? _artwork;
    private static IReadOnlyList<string> ArtworkNames => Preferences.Artworks;
    private string? _imageName;
    private bool _showArchived;
    private string? _projectFilter;
    private string? _namedProjectId;
    private const int PageSize = 200;
    private int _rowLimit = PageSize;
    private bool _sidebar = true;
    private bool _closing;
    private bool _checkingClose;
    private bool _shutdownComplete;
    private bool _ready;
    private bool _settingsOpen;
    private int _listRequest;
    private string _requestedQuery = "";
    private int _openRequest;
    private string? _inspector;
    private Task? _polling;

    internal bool SendOnEnter => _host.Settings.SendOnEnter;
    internal ChatViewModel CurrentChat => _current;
    internal AgentHost Host => _host;

    public MainWindow() : this((Avalonia.Application.Current as App)?.StartupHost
        ?? throw new InvalidOperationException("A profile must be selected before opening the main window.")) { }

    public MainWindow(AgentHost host) : this(host, new DesktopLaunch()) { }

    internal MainWindow(AgentHost host, DesktopLaunch launch, bool startPrivateClient = false)
    {
        _host = host;
        InitializeComponent();
        PrimaryPane.DataContext = _current;
        BindPane(PrimaryPane);
        DataContext = _current;
        _draftTimer.Tick += (_, _) => { _draftTimer.Stop(); Run(() => SaveDraftAsync(_current)); };
        _queryTimer.Tick += (_, _) => { _queryTimer.Stop(); Run(RefreshAsync); };
        _refreshTimer.Tick += (_, _) => Run(RefreshAsync);
        _observationTimer.Tick += (_, _) => Run(ObservePanesAsync);
        _groupTimer.Tick += (_, _) => RefreshActiveGroup();
        ActualThemeVariantChanged += (_, _) => SetArt();
        SizeChanged += (_, _) => FitPanels();
        bool check = startPrivateClient && launch is { Session: null, NewChat: false, Workspace: null, Model: null };
        Shell.IsVisible = !check;
        StartingProfile.IsVisible = check;
        Opened += (_, _) => Run(() => OpenProfileAsync(launch, check));
        Closing += ClosingWindow;
        Closed += (_, _) => _artwork?.Dispose();
    }

    private async Task StartAsync(DesktopLaunch? launch = null)
    {
        App.SetAppearance(_host.Settings);
        var displayError = LoadPrivateDisplay();
        _ready = true;
        SetArt();
        FitPanels();
        var last = _host.Settings.LastSession;
        if (launch?.Session is { } selected)
            await OpenAsync(selected);
        else if (launch?.NewChat != true && last != null && _host.Store.Get(last) is { Archived: false })
            await OpenAsync(last);
        else
        {
            if (launch?.NewChat == true)
                _fresh = new ChatViewModel
                {
                    Workspace = launch.Workspace ?? _host.Settings.Workspace,
                    Model = launch.Model ?? _host.Settings.Model,
                    Draft = _host.Profile.ReadDraft()
                };
            await FreshAsync();
        }
        if (displayError != null) _current.Warning = displayError;
        ApplyTrayPreference();
        _refreshTimer.Start();
        _observationTimer.Start();
        _polling = PollAsync(_host, _lifetime.Token);
    }

    private async Task PollAsync(AgentHost host, CancellationToken token)
    {
        try { await Task.Run(() => host.Routines.RunAsync(token), token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Status.Text = "Routines stopped. " + Ui.Error(ex); }
    }

    internal void Run(Func<Task> action)
    {
        if (_closing) return;
        var task = GuardAsync(action);
        _tasks.Add(task);
        _ = RemoveAsync(task);
    }

    private async Task RemoveAsync(Task task)
    {
        await task;
        _tasks.Remove(task);
    }

    private async Task GuardAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_closing) _current.Warning = Ui.Error(ex);
        }
    }

    private async void ClosingWindow(object? sender, WindowClosingEventArgs e)
    {
        if (_shutdownComplete) return;
        e.Cancel = true;
        if (_closing || _checkingClose) return;
        _checkingClose = true;
        try
        {
            if (_ready && !await CanLeaveDraftsAsync()) return;
        }
        catch (Exception ex)
        {
            _current.Warning = "Could not save your draft. " + Ui.Error(ex);
            return;
        }
        finally { _checkingClose = false; }
        _closing = true;
        EndLiveView();
        RemoveTray();
        _refreshTimer.Stop();
        _observationTimer.Stop();
        _groupTimer.Stop();
        _draftTimer.Stop();
        _queryTimer.Stop();
        HideInspector();
        try
        {
            foreach (var chat in _open.Values) chat.Turn?.Cancel();
            await _lifetime.CancelAsync();
            if (_ownedModel is { } model) await ReleaseLocalModelAsync(model, false);
            if (_ownedCodex is { } codex) await ReleaseCodexAsync(codex, false);
            await DisposeApiAsync();
            if (_gateway != null) await _gateway.DisposeAsync();
            if (_messagingTask != null) await _messagingTask;
            await Task.WhenAll(_tasks.ToArray());
            if (_polling != null) await _polling;
        }
        catch (Exception ex) { Console.Error.WriteLine(Ui.Error(ex)); }
        finally
        {
            _host.Dispose();
            _lifetime.Dispose();
            _shutdownComplete = true;
            Dispatcher.UIThread.Post(Close);
        }
    }

    private void SetArt(Preferences? preview = null)
    {
        if (!_ready) return;
        var name = (preview ?? _host.Settings).Artwork;
        bool light = ActualThemeVariant == ThemeVariant.Light;
        if (name == "ascend" && light) name = "throne";
        if (name != _imageName)
        {
            _imageName = name;
            var old = _artwork;
            _artwork = null;
            if (name != "none" && ArtworkNames.Contains(name))
            {
                using var stream = AssetLoader.Open(new Uri($"avares://Hermes.Desktop/Assets/{name}.jpg"));
                _artwork = new Bitmap(stream);
            }
            Artwork.Source = _artwork;
            old?.Dispose();
        }
        ArtShade.Opacity = light ? .68 : .34;
    }

    private void FitPanels()
    {
        if (!_ready) return;
        if (SplitOpen && Bounds.Width < SplitMinimum) CollapseSplit();
        if (Bounds.Width < 980 && Inspector.IsVisible) Sidebar.IsVisible = false;
        else Sidebar.IsVisible = _sidebar && Bounds.Width >= (SplitOpen ? 1240 : Inspector.IsVisible ? 1230 : 930);
        SplitButton.IsVisible = !_current.Remote && Bounds.Width >= SplitMinimum;
        Sidebar.Width = Math.Clamp(Bounds.Width * .26, 274, 340);
        Inspector.Width = Math.Clamp(Bounds.Width * .32, 300, 450);
        if (Bounds.Width < 840 && Inspector.IsVisible) Inspector.Width = Math.Max(270, Bounds.Width - 360);
        Pinned.MaxHeight = Bounds.Height < 700 ? 74 : 144;
        AgentSection.IsVisible = Bounds.Height >= 620 && !Query.IsVisible;
        BotsButton.IsVisible = Bounds.Height >= 560;
        ApiButton.IsVisible = !_current.Remote && Bounds.Height >= 600;
        if (TabScroll != null) TabScroll.MaxWidth = Math.Max(200, Bounds.Width - 340);
    }

    private void ToggleSidebar(object? sender, RoutedEventArgs e)
    {
        _sidebar = !Sidebar.IsVisible;
        if (_sidebar && Bounds.Width < 1240) CollapseSplit();
        if (_sidebar && Bounds.Width < 1230) HideInspector();
        Sidebar.IsVisible = _sidebar;
    }

    private void Chats(object? sender, RoutedEventArgs e)
    {
        HideInspector();
        if (!Sidebar.IsVisible) ToggleSidebar(null, e);
        _showArchived = false;
        _projectFilter = null;
        _namedProjectId = null;
        _rowLimit = PageSize;
        Query.Text = "";
        Query.IsVisible = false;
        FitPanels();
        Sidebar.IsVisible = true;
        Run(RefreshAsync);
        Chat.Composer.Focus();
    }

    private void Select(ChatViewModel chat)
    {
        if (OtherPane?.DataContext == chat)
        {
            ActivatePane(OtherPane);
            Chat.Composer.Focus();
            return;
        }
        _draftTimer.Stop();
        _current.PropertyChanged -= DraftChanged;
        if (_current != chat)
        {
            LeaveReview(_current);
            EndLiveView();
        }
        _current = chat;
        if (!chat.Busy) chat.SetProgress(_toolProgress);
        RestoreInput(chat);
        RestoreBackgroundLabel(chat);
        if (chat.IsGroup) _groupTimer.Start();
        else _groupTimer.Stop();
        Chat.DataContext = chat;
        DataContext = chat;
        _current.PropertyChanged += DraftChanged;
        if (Bounds.Width < 930) Sidebar.IsVisible = false;
        HideInspector();
        RefreshHeader();
        Chat.Composer.Focus();
        Chat.Follow(true);
    }

    private void DraftChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_closing || e.PropertyName != nameof(ChatViewModel.Draft)) return;
        _draftTimer.Stop();
        _draftTimer.Start();
    }

    private Task SaveDraftAsync(ChatViewModel chat, bool fromQueue = false)
    {
        if (chat.BrowsingInput) chat.RememberInput(ViewFor(chat)?.Position);
        // EnqueueInput compares the saved draft and clears it in the same transaction. An
        // autosave in between taking that snapshot and committing it is a false conflict.
        if (!fromQueue && chat.SavingInput is { IsCompleted: false } pending)
            return SaveAfterQueueAsync(chat, pending);
        if (chat.Removed)
        {
            if (chat.DraftConflict) throw new InvalidOperationException(RecoverMissingDraft);
            return Task.CompletedTask;
        }
        if (!_ready || chat.Remote || chat.ApiManaged || SideDraft(chat.Draft) || !chat.DraftConflict && chat.SavedText == chat.Draft &&
            (chat.Draft.Length == 0 || chat.Id != null || chat.SavedWorkspace == chat.Workspace)) return Task.CompletedTask;
        if (chat.Id is { } id)
        {
            if (!TrySaveEditor(chat)) throw new InvalidOperationException(DraftChangedElsewhere);
        }
        else if (chat.Id == null && chat == _fresh)
        {
            FreshDraft.Save(_host.Profile, chat.Draft, chat.Workspace, chat.SavedText);
            chat.SavedWorkspace = chat.Workspace;
        }
        chat.SavedText = chat.Draft;
        return Task.CompletedTask;
    }

    private async Task SaveAfterQueueAsync(ChatViewModel chat, Task pending)
    {
        var host = _host;
        await pending;
        if (host == _host && !_closing) await SaveDraftAsync(chat);
    }

    private void RefreshHeader()
    {
        string profile = _current.Remote ? _gateway?.ProfileId ?? "default" : _host.Profile.Name;
        AgentName.Text = profile;
        Device.Text = _current.Remote ? "Hermes gateway" : "This device";
        Connection.Text = _current.Remote ? _gateway?.IsConnected == true ? "CONNECTED" : "OFFLINE" : "LOCAL";
        UpdatePaneLabels(profile);
        ModelIndicator.IsVisible = _ownedModel != null && _current.LocalModel == null;
        CodexIndicator.IsVisible = _ownedCodex != null && _current.Codex == null;
        ShowDispatchState(!_current.Remote && _host.Pause.IsPaused);
        DiskReminder.IsVisible = _lowSpaceProfile == _host && !_current.Remote;
        Status.Text = _current.Codex != null ? "Codex · Isolated text chat" : _current.RunsLocalModel ? "Private local chat" :
            _current.ApiManaged ? "Shared with API clients" : _current.Workspace ?? (_current.Remote ? "Hermes gateway" : "Local agent");
        Title = _current.Title + " · Hermes";
        AgentCount.Text = _current.Remote ? "" : _host.Profile.Names().Count().ToString();
        ArchiveButton.IsVisible = ImportButton.IsVisible = ProjectsButton.IsVisible = !_current.Remote;
        ProjectFilter.IsVisible = !_current.Remote;
        InboxButton.IsVisible = true;
        HistoryFilter.IsVisible = !_current.Remote;
        ActivityButton.IsVisible = !_current.IsGroup;
        GroupButton.IsVisible = _current.Remote;
        RecordTab(_current);
    }

    private async Task RefreshAsync()
    {
        _queryTimer.Stop();
        var request = ++_listRequest;
        var query = Query.Text?.Trim() ?? "";
        _requestedQuery = query;
        var archived = _showArchived;
        var project = _projectFilter;
        var namedId = _namedProjectId;
        ProjectInfo? named = null;
        var limit = _rowLimit;
        bool more = false;
        List<ChatRow> rows;
        if (_gateway is { } client)
        {
            if (!client.IsConnected) return;
            var list = await client.ListAsync(query.Length == 0 ? null : query, _lifetime.Token);
            if (request != _listRequest || _gateway != client || _closing) return;
            if (query.Length == 0) GatewayUnread(list.Any(s => s.Unread));
            rows = list.Select(s => new ChatRow(s.Id, s.Title, s.LastActiveAt, s.IsPinned,
                s.Id == _current.Id, s.IsRunning, Unread: s.Unread)).ToList();
        }
        else
        {
            var store = _host.Store;
            var tabIds = _tabs.Select(tab => tab.Session).OfType<string>().ToArray();
            var (list, tints) = await Task.Run(() =>
            {
                IReadOnlyList<ConversationRow> matches;
                if (namedId != null && store.GetProject(namedId) is { Archived: false } selection)
                {
                    named = selection;
                    matches = store.BrowseProject(selection.Id, query, archived, limit + 1);
                }
                else matches = store.Browse(query, project, archived, limit + 1);
                return (matches, ChatTint.Load(store, matches.Select(r => r.Id).Concat(tabIds)));
            });
            if (request != _listRequest || _closing || _gateway != null || _host.Store != store) return;
            UpdateTabColors(tints);
            more = list.Count > limit;
            rows = list.Take(limit).Select(r => new ChatRow(r.Id, r.Title, r.Updated, r.Pinned,
                r.Id == _current.Id, _open.GetValueOrDefault(r.Id) is { Busy: true } or { WorkingElsewhere: true },
                r.Snippet, r.ApiManaged, r.UnreadSequence != null)
                { UnreadSequence = r.UnreadSequence, Tint = tints.GetValueOrDefault(r.Id) }).ToList();
        }
        if (request != _listRequest || _closing) return;
        if (_gateway == null) RefreshUnread();
        var split = !archived && query.Length == 0 && Bounds.Height >= 620;
        PinnedHeader.IsVisible = split;
        NoPins.IsVisible = split && !rows.Any(s => s.Pinned);
        Pinned.IsVisible = split && !NoPins.IsVisible;
        var pins = rows.Where(r => r.Pinned).ToArray();
        if (Pinned.ItemsSource is not IEnumerable<ChatRow> oldPins || !oldPins.SequenceEqual(pins))
            Pinned.ItemsSource = pins;
        var recent = rows.Where(r => !r.Pinned || !split).ToList();
        if (Recent.ItemsSource is not IEnumerable<ChatRow> oldRows || !oldRows.SequenceEqual(recent))
            Recent.ItemsSource = recent;
        ListTitle.Text = archived ? "Archived chats" : query.Length == 0 ? "Recent chats" : "Search results";
        MoreChats.IsVisible = more;
        _namedProjectId = named?.Id;
        ProjectFilter.Classes.Set("selected", project != null || named != null);
        if (named != null) ListTitle.Text += " · " + named.Name;
        else if (project != null)
            ListTitle.Text += project.Length == 0 ? " · No project" : " · " + Path.GetFileName(Path.TrimEndingDirectorySeparator(project));
        ToolTip.SetTip(ListTitle, named?.Name ?? (project is { Length: > 0 } ? project : null));
        ArchiveLabel.Text = archived ? "Back to chats" : "Archived";
        ListEmpty.Text = query.Length == 0 && !archived ? "No recent chats" : "No matching chats";
        ListEmpty.IsVisible = recent.Count == 0;
        ChatCount.Text = rows.Count == 1 ? "1 CHAT" : $"{rows.Count}{(more ? "+" : "")} CHATS";
    }
}
