using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Hermes.Core;
using Hermes.Gateway;
using Hermes.Storage;

namespace Hermes.Desktop.ViewModels;

public sealed partial class ChatViewModel
{
    // Search can open a different slice while the live transcript continues receiving events.
    private ChatViewModel? _reading;
    private bool _hasEarlier;
    private bool _hasLater;
    private long _firstSequence;
    private int _pages;
    internal int HistoryVersion { get; private set; }
    internal GatewayTranscriptCursor? OlderCursor { get; private set; }
    internal long BeforeSequence => (_reading ?? this)._firstSequence;
    internal long AfterSequence => (_reading ?? this).LastSequence;
    internal bool PageLimitReached => _pages >= 4 && !Remote;
    public ObservableCollection<ChatItem> DisplayedItems => _reading?.Items ?? Items;
    public bool ReadingHistory => _reading != null;
    public bool HasEarlier => !Removed && (_reading ?? this)._hasEarlier;
    public bool HasLater => !Removed && _reading?._hasLater == true;
    public bool ShowNavigation => HasEarlier || ReadingHistory;
    [ObservableProperty] public partial bool LoadingHistory { get; set; }

    private void NavigationChanged(bool replace = false)
    {
        HistoryVersion++;
        if (replace) OnPropertyChanged(nameof(DisplayedItems));
        OnPropertyChanged(nameof(HasEarlier));
        OnPropertyChanged(nameof(HasLater));
        OnPropertyChanged(nameof(ReadingHistory));
        OnPropertyChanged(nameof(ShowNavigation));
        if (ShowNavigation) Empty = false;
    }

    internal void LoadWindow(TranscriptPage page)
    {
        Load(page.Messages, page.PreviewSequences, page.LeadingToolArguments);
        _firstSequence = page.FirstSequence;
        _hasEarlier = page.HasOlder;
        _hasLater = page.HasNewer;
        _pages = 1;
        if (page.Reset) _reading = null;
        NavigationChanged(page.Reset);
    }

    internal void AppendWindow(TranscriptPage page)
    {
        if (page.Reset || LastSequence == 0)
        {
            LoadWindow(page);
            return;
        }
        foreach (var (id, value) in page.LeadingToolArguments) _arguments.TryAdd(id, value);
        foreach (var row in page.Messages)
            if (row.Sequence > LastSequence) Commit(row, preview: page.PreviewSequences.Contains(row.Sequence));
    }

    internal void LoadConnectedWindow(GatewaySnapshot snapshot)
    {
        // A remount replaces opaque gateway cursors. Keep a page being read intact until
        // the reader explicitly returns to the new live view.
        if (_pages > 1 && !Following && _reading == null)
        {
            _reading = new ChatViewModel { Remote = true };
            foreach (var item in Items.Where(row => !row.IsStreaming)) _reading.Items.Add(item);
        }
        Load(snapshot.Messages, snapshot.PreviewSequences);
        MarkInterrupted(snapshot.InterruptedSequences);
        OlderCursor = snapshot.OlderCursor;
        _hasEarlier = OlderCursor != null;
        _pages = 1;
        if (snapshot.PartialAssistant is { Length: > 0 } partial) Stream(partial);
        NavigationChanged();
    }

    internal void ReadWindow(TranscriptPage page)
    {
        _reading = new ChatViewModel { ApiManaged = ApiManaged };
        _reading.SetProgress(Progress);
        _reading.LoadWindow(page);
        Following = false;
        NavigationChanged(true);
    }

    internal void ShowLatest()
    {
        if (_reading == null) return;
        _reading = null;
        Empty = Items.Count == 0 && !_hasEarlier;
        NavigationChanged(true);
    }

    internal void PrependWindow(TranscriptPage page)
    {
        Prepend(page.Messages, page.PreviewSequences, page.LeadingToolArguments);
        _firstSequence = page.FirstSequence;
        _hasEarlier = page.HasOlder;
        NavigationChanged();
    }

    internal void PrependWindow(GatewayTranscriptPage page)
    {
        Prepend(page.Messages, page.PreviewSequences, null);
        MarkInterrupted(page.InterruptedSequences);
        OlderCursor = page.OlderCursor;
        _hasEarlier = OlderCursor != null;
        NavigationChanged();
    }

    private void Prepend(IReadOnlyList<ChatMessage> messages, IReadOnlySet<long> previews,
        IReadOnlyDictionary<string, string>? leading)
    {
        // Load into a separate projection so an older tool call cannot end a live stream,
        // alter the high-water mark, or overwrite arguments awaited by the live turn.
        var older = new ChatViewModel { Remote = Remote, ApiManaged = ApiManaged };
        var existing = Items.Where(row => row.Source.Sequence > 0).Select(row => row.Source.Sequence).ToHashSet();
        older.Load(messages.Where(m => m.Sequence <= 0 || existing.Add(m.Sequence)).ToArray(), previews, leading);
        foreach (var receipt in Items.TakeWhile(row => row.IsTool))
            if (receipt.Source.ToolCallId is { } id && older._arguments.Remove(id, out var args))
                receipt.IncludeArguments(args);
        for (int i = older.Items.Count - 1; i >= 0; i--) Items.Insert(0, older.Items[i]);
        ReapplyProgress();
        if (Items.Count != 0) Empty = false;
        _pages++;
    }

    internal void ReplacePreview(ChatItem preview, ChatMessage full)
    {
        var items = DisplayedItems;
        int index = items.IndexOf(preview);
        if (!preview.CanLoadFull || preview.Source.Sequence != full.Sequence || index < 0) return;
        var item = CreateItem(full, null, false);
        item.Expanded = preview.Expanded;
        item.Interrupted = preview.Interrupted;
        item.ToolMilliseconds = preview.ToolMilliseconds;
        items[index] = item;
        (_reading ?? this).ReapplyProgress();
    }

    internal void MarkInterrupted(IReadOnlySet<long> sequences)
    {
        if (sequences.Count == 0) return;
        foreach (var row in Items)
            if (row.IsUser && row.Source.Sequence > 0 && sequences.Contains(row.Source.Sequence)) row.Interrupted = true;
        _reading?.MarkInterrupted(sequences);
    }
}
