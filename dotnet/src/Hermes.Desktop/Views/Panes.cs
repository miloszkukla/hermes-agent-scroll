using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Hermes.Application;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private const int SplitMinimum = 890;
    private ChatView? _rightPane;
    private bool _rightSelected;
    private readonly Dictionary<string, string> _personalities = [];
    internal bool SplitOpen => _rightPane != null;
    internal ChatView Chat => _rightSelected ? _rightPane! : PrimaryPane;
    internal ChatView? OtherPane => _rightSelected ? PrimaryPane : _rightPane;

    private ChatView? ViewFor(ChatViewModel chat) => Chat.DataContext == chat ? Chat :
        OtherPane?.DataContext == chat ? OtherPane : null;

    private void BindPane(ChatView pane)
    {
        pane.ShowTimestamps = PrimaryPane.ShowTimestamps;
        pane.AddHandler(PointerPressedEvent, (_, _) => ActivatePane(pane), RoutingStrategies.Tunnel);
        pane.GotFocus += (_, _) => ActivatePane(pane);
    }

    private void ActivatePane(ChatView pane)
    {
        if (!SplitOpen || _closing || pane != OtherPane || pane.DataContext is not ChatViewModel next) return;
        ++_openRequest;
        _draftTimer.Stop();
        var previous = _current;
        previous.PropertyChanged -= DraftChanged;
        _rightSelected = pane != PrimaryPane;
        LeaveReview(previous);
        EndLiveView();
        _current = next;
        _current.PropertyChanged += DraftChanged;
        DataContext = next;
        Run(async () =>
        {
            await SaveDraftAsync(previous);
            Remember(next.Id);
            RefreshHeader();
            await RefreshAsync();
        });
    }

    private void ToggleSplit(object? sender, RoutedEventArgs e) => Run(() => SplitAsync());

    internal async Task SplitAsync(string? beside = null)
    {
        if (_current.Remote) throw new InvalidOperationException("Split view is available for chats on this device.");
        if (Bounds.Width < SplitMinimum) throw new InvalidOperationException("Widen the window to open two chats.");
        if (SplitOpen && beside == null)
        {
            CollapseSplit();
            Chat.Composer.Focus();
            return;
        }
        if (beside != null && beside == _current.Id) return;
        if (beside == null && _current.Id == null)
            beside = _host.Store.List(limit: 1).FirstOrDefault()?.Id ??
                throw new InvalidOperationException("Start a conversation before splitting the view.");

        HideInspector();
        if (OtherPane is { } other)
        {
            ActivatePane(other);
            if (_current.Id == beside) { Chat.Composer.Focus(); return; }
        }
        else
        {
            var next = new ChatView { DataContext = null };
            Grid.SetColumn(next, 2);
            BindPane(next);
            Panes.Children.Add(next);
            _rightPane = next;
            _rightSelected = true;
            Panes.ColumnDefinitions[0].MinWidth = 365;
            Panes.ColumnDefinitions[1].Width = new GridLength(3);
            Panes.ColumnDefinitions[2].MinWidth = 365;
            Panes.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
            PaneSplitter.IsVisible = true;
            SplitButton.Classes.Set("selected", true);
            ToolTip.SetTip(SplitButton, "Keep focused chat  ·  Ctrl+Shift+S");
            FitPanels();
        }

        try
        {
            if (beside != null) await OpenAsync(beside);
            else await FreshAsync();
            var selected = Chat;
            // A newly attached text box is focusable only after its pane has completed layout.
            if (!selected.Composer.IsFocused)
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (Chat == selected && SplitOpen) selected.Composer.Focus();
                }, DispatcherPriority.Loaded);
        }
        finally
        {
            if (Chat.DataContext == null) CollapseSplit();
        }
    }

    private void CollapseSplit()
    {
        if (_rightPane is not { } right) return;
        bool moveFocus = right.IsKeyboardFocusWithin;
        _rightPane = null;
        _rightSelected = false;
        right.DataContext = null;
        Panes.Children.Remove(right);
        PrimaryPane.DataContext = _current;
        Panes.ColumnDefinitions[0].MinWidth = 0;
        Panes.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
        Panes.ColumnDefinitions[2].MinWidth = 0;
        Panes.ColumnDefinitions[1].Width = Panes.ColumnDefinitions[2].Width = new GridLength(0);
        PaneSplitter.IsVisible = false;
        SplitButton.Classes.Set("selected", false);
        ToolTip.SetTip(SplitButton, "Split chats  ·  Ctrl+Shift+S");
        UpdatePaneLabels(_host.Profile.Name);
        FitPanels();
        if (moveFocus) Chat.Composer.Focus();
    }

    private void UpdatePaneLabels(string profile)
    {
        bool first = !_current.Remote && _host.Store.List(limit: 1).Count == 0;
        SplitButton.IsEnabled = !first;
        void ApplyLabels(ChatView view)
        {
            if (view.DataContext is not ChatViewModel chat) return;
            var personality = PersonalityFor(chat);
            string suffix = personality == null ? "" : $"  //  {personality}";
            view.PaneTitle.IsVisible = SplitOpen;
            view.PaneTitle.Opacity = view == Chat ? 1 : .68;
            view.Identity.Text = SplitOpen ? ((view == Chat ? "ACTIVE" : "CHAT") + suffix).ToUpperInvariant() :
                $"{Device.Text}  //  {profile}{suffix}".ToUpperInvariant();
            view.Identity.MaxWidth = SplitOpen ? 145 : 390;
            view.AccessLabel.Text = _host.Settings.Access switch { AccessMode.ReadOnly => "Read only", AccessMode.Chat => "Chat only", _ => "Ask" };
            view.Greeting.Text = chat.Codex != null ? "Codex is ready" : chat.RunsLocalModel ? "Your local model is ready" :
                chat.IsGroup ? chat.Title : chat.Remote ? "Hermes Agent" : first ? "Welcome to Hermes Agent" : "Welcome back.";
        }
        ApplyLabels(PrimaryPane);
        if (_rightPane != null) ApplyLabels(_rightPane);
    }

    private string? PersonalityFor(ChatViewModel chat) => chat.Remote ? null : _personalities.GetValueOrDefault(chat.Id ?? "");

    private async Task ChoosePersonalityAsync(string? value = null)
    {
        if (_current.RunsLocalModel) throw new InvalidOperationException("The local text model uses a fixed system prompt.");
        if (_current.Remote) { await GatewayCommandAsync("/personality " + value); return; }
        var chat = _current;
        if (value is null or "list")
        {
            var options = new ComboBox { ItemsSource = Personalities.Names, SelectedItem = PersonalityFor(chat) ?? "none" };
            var description = Ui.Label("");
            void Describe()
            {
                string guide = Personalities.Description(options.SelectedItem as string);
                description.Text = guide.Length == 0 ? "Keep the agent’s usual response style." : guide;
            }
            options.SelectionChanged += (_, _) => Describe();
            Describe();
            var dialog = new Sheet("Chat personality", "Apply", 560, 420);
            dialog.Form.Children.Add(Ui.Field("Style for this conversation", options,
                "Applies to future turns while this profile is open. Your agent identity stays unchanged."));
            dialog.Form.Children.Add(description);
            if (!await dialog.OpenAsync(this, options, _lifetime.Token)) return;
            value = options.SelectedItem as string;
        }
        var name = Personalities.Normalize(value);
        if (name == "none") _personalities.Remove(chat.Id ?? "");
        else _personalities[chat.Id ?? ""] = name;
        RefreshHeader();
    }
}
