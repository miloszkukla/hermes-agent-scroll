using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hermes.Core;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class ChatView : UserControl
{
    public static readonly StyledProperty<bool> ShowTimestampsProperty =
        AvaloniaProperty.Register<ChatView, bool>(nameof(ShowTimestamps), true);

    public bool ShowTimestamps
    {
        get => GetValue(ShowTimestampsProperty);
        set => SetValue(ShowTimestampsProperty, value);
    }

    private ChatViewModel? _chat;
    private ScrollViewer? _scroll;
    private bool _jumpPending;
    private bool _moving;
    private MainWindow Owner => (MainWindow)TopLevel.GetTopLevel(this)!;

    public ChatView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            ResetReactions();
            DismissCompletions();
            _options = null;
            if (_chat != null)
            {
                _chat.PropertyChanged -= Changed;
                _chat.Files.CollectionChanged -= FilesChanged;
            }
            ResetInputUndo();
            ResetBusyInput();
            _chat = DataContext as ChatViewModel;
            if (_chat != null)
            {
                _chat.PropertyChanged += Changed;
                _chat.Files.CollectionChanged += FilesChanged;
                UpdateLayoutState();
                Follow(true);
            }
        };
        Loaded += (_, _) =>
        {
            RefreshBusyHint();
            AttachTranscriptScroll();
            Follow(true);
        };
        Unloaded += (_, _) =>
        {
            ResetReactions();
            DismissCompletions();
            if (_scroll != null) _scroll.ScrollChanged -= Scrolled;
            _scroll = null;
        };
        SizeChanged += (_, _) => UpdateLayoutState();
        Composer.AddHandler(KeyDownEvent, ComposerKey, RoutingStrategies.Tunnel);
        Composer.AddHandler(TextInputEvent, BusyTyping, RoutingStrategies.Tunnel);
        Composer.PastingFromClipboard += (_, _) =>
        {
            ResetBusyInput();
            if (_chat is { BrowsingInput: false }) _chat.PastedInput = true;
        };
        Composer.LostFocus += (_, _) => DismissCompletions();
        Composer.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty && _expectedText != Composer.Text) ResetBusyInput();
            if (e.Property == TextBox.CaretIndexProperty && _chat?.Draft.Contains('@') == true) UpdateCompletions();
        };
        Transcript.AddHandler(PointerWheelChangedEvent, (_, e) =>
        {
            if (_chat != null && e.Delta.Y > 0) _chat.Following = false;
        }, RoutingStrategies.Tunnel);
    }

    private void FilesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => UpdateLayoutState();

    private void Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ChatViewModel.HasBrowser) or nameof(ChatViewModel.RunsLocalModel) or nameof(ChatViewModel.HasReplyTarget))
        {
            _options = null;
            DismissCompletions();
        }
        if (e.PropertyName == nameof(ChatViewModel.LiveText) && _chat?.HasLiveText == true)
            Dispatcher.UIThread.Post(() => LiveScroll.ScrollToEnd(), DispatcherPriority.Background);
        if (e.PropertyName == nameof(ChatViewModel.Draft)) UpdateCompletions();
        if (e.PropertyName == nameof(ChatViewModel.BrowsingInput))
        {
            DismissCompletions();
            ResetInputUndo();
        }
        if (e.PropertyName is nameof(ChatViewModel.Busy) or nameof(ChatViewModel.Submitting) or
            nameof(ChatViewModel.Workspace) or nameof(ChatViewModel.HasComposer)) DismissCompletions();
        if (e.PropertyName is nameof(ChatViewModel.Empty) or nameof(ChatViewModel.EditorText) or nameof(ChatViewModel.Busy)
            or nameof(ChatViewModel.BrowsingInput) or nameof(ChatViewModel.DraftConflict) or nameof(ChatViewModel.WorkingElsewhere)
            or nameof(ChatViewModel.CanPost) or nameof(ChatViewModel.CanSteer) or nameof(ChatViewModel.Submitting) or nameof(ChatViewModel.Model)
            or nameof(ChatViewModel.QueueLabel) or nameof(ChatViewModel.HasComposer) or nameof(ChatViewModel.HasGoal) or nameof(ChatViewModel.HasLoop)
            or nameof(ChatViewModel.RunsLocalModel) or nameof(ChatViewModel.HasReasoning) or nameof(ChatViewModel.HasBrowser))
            UpdateLayoutState();
    }

    private void UpdateLayoutState()
    {
        if (_chat == null) return;
        RefreshBusyHint();
        var empty = _chat.Empty;
        Grid.SetRow(Entry, empty ? 1 : 3);
        Entry.VerticalAlignment = empty ? Avalonia.Layout.VerticalAlignment.Center : Avalonia.Layout.VerticalAlignment.Bottom;
        Entry.MaxWidth = empty ? 660 : 960;
        var welcome = empty && Bounds.Height > 405 && _chat.Files.Count == 0 && !_chat.Remote && _chat.HasComposer && !_chat.HasGoal && !_chat.HasLoop;
        GettingStarted.IsVisible = welcome && string.IsNullOrWhiteSpace(_chat.Model);
        Suggestions.IsVisible = welcome && !GettingStarted.IsVisible && !_chat.RunsLocalModel;
        Greeting.IsVisible = empty && Bounds.Height > 360 && _chat.Files.Count < 3 && _chat.HasComposer && !_chat.HasGoal && !_chat.HasLoop;
        Greeting.FontSize = Bounds.Width < 510 ? 23 : 31;
        Composer.MaxHeight = Bounds.Height < 560 ? 84 : 172;
        Composer.IsReadOnly = (_chat.BrowsingInput || _chat.HasReplyTarget) && (_chat.Busy || _chat.Submitting);
        Composer.PlaceholderText = _chat.Codex != null ? "Message Codex with text only" : _chat.RunsLocalModel ? "Message your local model" :
            _chat.IsGroup ? "Message the group, or use @name" : empty ? "Start with a goal" : "Message Hermes";
        ProjectButton.IsVisible = !_chat.Remote && Bounds.Width > 480;
        PermissionsButton.IsVisible = !_chat.Remote;
        bool command = MainWindow.IsOperatorCommand(_chat.Draft);
        SteerButton.IsVisible = _chat.Codex == null && _chat.Busy && (_chat.CanSteer || command) && !_chat.IsGroup && !_chat.BrowsingInput;
        SteerButton.Content = command ? "Run" : "Steer";
        ToolTip.SetTip(SteerButton, command ? "Run this command" : "Add this text to the active turn  ·  Ctrl+G");
        SteerButton.IsEnabled = !_chat.Submitting && !string.IsNullOrWhiteSpace(_chat.Draft) && (command || _chat.Files.Count == 0);
        QueueButton.IsVisible = _chat.Codex == null && _chat.QueueLabel != null && !_chat.BrowsingInput && !_chat.HasReplyTarget;
        SendButton.IsEnabled = !_chat.Busy && !_chat.Submitting && (_chat.CanPost || MainWindow.LiveCommand(_chat.Draft)) &&
            (_chat.BrowsingInput ? !_chat.WorkingElsewhere && !_chat.DraftConflict && !string.IsNullOrWhiteSpace(_chat.EditorText) :
                !string.IsNullOrWhiteSpace(_chat.Draft) || _chat.Files.Count != 0);
        SendButton.Classes.Set("primary", SendButton.IsEnabled);
        SendButton.Classes.Set("compact", !SendButton.IsEnabled);
        if (empty) Jump.IsVisible = false;
    }

    // A pane opened on an empty chat may not have a list template until the first reply.
    private void AttachTranscriptScroll()
    {
        if (_scroll != null || !IsLoaded) return;
        _scroll = Transcript.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (_scroll != null) _scroll.ScrollChanged += Scrolled;
    }

    private void Scrolled(object? sender, ScrollChangedEventArgs e)
    {
        if (_chat == null || _scroll == null || _moving || _chat.Empty || _chat.ReadingHistory) return;
        var below = _scroll.Extent.Height - _scroll.Viewport.Height - _scroll.Offset.Y;
        if (e.OffsetDelta.Y < -1 && e.ExtentDelta.Y == 0) _chat.Following = false;
        else if (below <= 12) _chat.Following = true;
        Jump.IsVisible = !_chat.Following && below > 24;
    }

    internal void Follow(bool force = false)
    {
        if (_chat == null || _chat.ReadingHistory) return;
        if (force) _chat.Following = true;
        if (!_chat.Following || _jumpPending || _chat.Items.Count == 0) return;
        _jumpPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _jumpPending = false;
            if (_chat?.Following != true || _chat.ReadingHistory || _chat.Items.Count == 0) return;
            _moving = true;
            Transcript.ScrollIntoView(_chat.Items.Count - 1);
            Jump.IsVisible = false;
            Dispatcher.UIThread.Post(() =>
            {
                AttachTranscriptScroll();
                if (_chat?.Following == true) _scroll?.ScrollToEnd();
                _moving = false;
            }, DispatcherPriority.Background);
        }, DispatcherPriority.Loaded);
    }

    internal void FindItem(ChatItem item)
    {
        if (_chat == null) return;
        _chat.Following = false;
        Transcript.ScrollIntoView(item);
    }

    private void ComposerKey(object? sender, KeyEventArgs e)
    {
        BusyEditing(e);
        if (HandleCompletion(e) || NavigateInput(e)) return;
        if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift) &&
            (Owner.SendOnEnter || (e.KeyModifiers & (KeyModifiers.Meta | KeyModifiers.Control)) != 0))
        {
            e.Handled = true;
            if (_chat != null && !HandleBusyEnter(_chat)) Owner.Run(Owner.SendAsync);
        }
        else if (e.Key == Key.Tab && _chat is { Draft: "/", IsGroup: false, BrowsingInput: false })
        {
            e.Handled = true;
            Owner.CommandMenu(Composer);
        }
    }

    private void Dismiss(object? sender, RoutedEventArgs e) => _chat!.Warning = null;
    private void ReviewDrafts(object? sender, RoutedEventArgs e)
    {
        ReturnToDraft();
        if (_chat is { BrowsingInput: false } chat) Owner.Run(() => Owner.CompareDraftsAsync(chat));
    }
    private void ManageGoal(object? sender, RoutedEventArgs e) => Owner.Run(() => Owner.ManageGoalAsync(_chat!));
    private void ManageLoop(object? sender, RoutedEventArgs e) => Owner.Run(() => Owner.ManageLoopAsync(_chat!));
    private void Send(object? sender, RoutedEventArgs e) => Owner.Run(Owner.SendAsync);
    private void PrivateCopy(object? sender, RoutedEventArgs e)
    {
        if (_chat is { ApiManaged: true, Id: { } id }) Owner.Run(() => Owner.BranchByIdAsync(id));
    }
    private void Stop(object? sender, RoutedEventArgs e) => Owner.Run(Owner.StopAsync);
    private void EndPreview(object? sender, RoutedEventArgs e) => Owner.EndLiveView(_chat);

    private void DisconnectReader(object? sender, RoutedEventArgs e)
    {
        if (_chat != null) MainWindow.DisconnectReader(_chat);
    }

    private void NormalSpeed(object? sender, RoutedEventArgs e)
    {
        if (_chat != null) MainWindow.ClearSpeed(_chat);
    }
    private void ResetReasoning(object? sender, RoutedEventArgs e)
    {
        if (_chat != null) MainWindow.ClearReasoning(_chat);
    }
    private void Steer(object? sender, RoutedEventArgs e)
    {
        if (_chat != null && MainWindow.IsOperatorCommand(_chat.Draft)) Owner.Run(Owner.SendAsync);
        else Owner.Run(Owner.SteerAsync);
    }
    private void ShowQueue(object? sender, RoutedEventArgs e) => Owner.QueueMenu(QueueButton);
    private void OpenWorkers(object? sender, RoutedEventArgs e) => Owner.Run(Owner.ShowWorkersAsync);
    private void OpenBackground(object? sender, RoutedEventArgs e) => Owner.Run(() => Owner.ShowBackgroundAsync());
    private void Attach(object? sender, RoutedEventArgs e) => Owner.Run(Owner.AttachAsync);
    private void Transcribe(object? sender, RoutedEventArgs e) => Ui.Menu((Control)sender!,
    [
        ("Record a voice note…", () => Owner.Run(Owner.RecordVoiceAsync)),
        ("Transcribe an audio file…", () => Owner.Run(Owner.TranscribeAsync))
    ]);

    private void Speak(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ChatItem item }) Owner.Run(() => Owner.SpeakAsync(item.Text));
    }
    private void Model(object? sender, RoutedEventArgs e) => Owner.Run(Owner.ChooseModelAsync);
    private void StopModel(object? sender, RoutedEventArgs e)
    {
        if (_chat?.Codex is { } codex) Owner.Run(() => Owner.StopCodexAsync(codex));
        else if (_chat?.LocalModel is { } local) Owner.Run(() => Owner.StopModelAsync(local));
    }
    private void Connect(object? sender, RoutedEventArgs e) => Owner.Run(Owner.GatewayAsync);
    private void ImportProfile(object? sender, RoutedEventArgs e) => Owner.Run(Owner.ImportProfileAsync);
    private void Project(object? sender, RoutedEventArgs e) => Owner.ProjectMenu(ProjectButton);
    private void Permissions(object? sender, RoutedEventArgs e) => Owner.PermissionsMenu(PermissionsButton);
    private void Commands(object? sender, RoutedEventArgs e) => Owner.CommandMenu((Control)sender!);
    private void Restore(object? sender, RoutedEventArgs e) => Owner.RestoreChat();
    private void JumpToEnd(object? sender, RoutedEventArgs e)
    {
        _chat?.ShowLatest();
        Follow(true);
    }

    private void SuggestProject(object? sender, RoutedEventArgs e) => Owner.Run(async () =>
    {
        if (_chat?.Workspace == null && !await Owner.PickProjectAsync()) return;
        Suggest("Explore this project. Explain its structure, how to run it and where to start reading.");
    });

    private void SuggestText(object? sender, RoutedEventArgs e) => Owner.Run(async () =>
    {
        await Owner.AttachAsync();
        if (_chat?.Files.Count > 0) Suggest("Summarize the attached document and highlight the key decisions and open questions.");
    });

    private void SuggestRoutine(object? sender, RoutedEventArgs e) => Owner.Run(() => Owner.EditRoutineAsync(null));

    private void Suggest(string text)
    {
        if (string.IsNullOrWhiteSpace(_chat!.Draft)) _chat.Draft = text;
        Composer.Focus();
        Composer.CaretIndex = _chat.Draft.Length;
    }

    private void ToggleDetail(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ChatItem item }) item.Expanded = !item.Expanded;
    }

    private void RemoveFile(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ChatAttachment file }) _chat?.Files.Remove(file);
    }

    private void CopyMessage(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ChatItem item })
            Owner.Run(() => Ui.CopyAsync(this, item.Text));
    }

    private void Branch(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ChatItem item }) Owner.Run(() => Owner.BranchAsync(item.Source));
    }

    private void Edit(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ChatItem item }) Owner.Run(() => Owner.BranchAsync(item.Source, true));
    }
}
