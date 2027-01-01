using Hermes.Application;

namespace Hermes.Desktop.ViewModels;

internal readonly record struct InputPosition(int Start, int End, int Caret);

internal sealed class InputEdits : Dictionary<InputEditKey, (string Text, InputPosition Position)> { }

public sealed partial class ChatViewModel
{
    // History edits live only in this chat window. They must never go through the ordinary
    // draft setter, autosave, command completion, or an active turn's steering buffer.
    internal InputEdits HistoryEdits { get; set; } = [];
    private InputPosition _present;
    private string _recalledText = "";

    internal RecalledInput? Recalling { get; private set; }
    public bool BrowsingInput => Recalling != null;
    public string EditorText
    {
        get => BrowsingInput ? _recalledText : Draft;
        set
        {
            value ??= "";
            if (BrowsingInput) SetProperty(ref _recalledText, value);
            else Draft = value;
        }
    }

    internal void RememberInput(InputPosition? position = null)
    {
        if (Recalling is not { } entry) return;
        var key = entry.EditKey;
        if (_recalledText == entry.Text || string.IsNullOrWhiteSpace(_recalledText))
        {
            HistoryEdits.Remove(key);
            return;
        }
        if (_recalledText.Length > 16384 || !HistoryEdits.ContainsKey(key) &&
            (HistoryEdits.Count >= 128 || HistoryEdits.Keys.Count(k => k.SessionId == Id) >= 32))
            throw new InvalidOperationException("The history edit limit was reached. Copy this edit, then clear it to continue.");
        var end = _recalledText.Length;
        HistoryEdits[key] = (_recalledText, position ?? new InputPosition(end, end, end));
    }

    internal InputPosition MoveInput(RecalledInput? next, InputPosition current)
    {
        if (next != null && (next.SessionId != Id || Recalling != null && !next.SameChat(Recalling)))
            throw new InvalidOperationException("The selected conversation changed. Return to your draft first.");
        if (Recalling != null) RememberInput(current);
        else _present = current;

        var position = _present;
        Recalling = next;
        _recalledText = "";
        if (next != null)
        {
            _recalledText = next.Text;
            position = new(next.Text.Length, next.Text.Length, next.Text.Length);
            if (HistoryEdits.TryGetValue(next.EditKey, out var saved))
                (_recalledText, position) = (saved.Text, saved.Position);
        }
        OnPropertyChanged(nameof(EditorText));
        OnPropertyChanged(nameof(BrowsingInput));
        return position;
    }

    internal void ClearInputHistory(bool submitted = false)
    {
        if (Recalling == null) return;
        if (submitted) HistoryEdits.Remove(Recalling.EditKey);
        else RememberInput();
        Recalling = null;
        _recalledText = "";
        OnPropertyChanged(nameof(EditorText));
        OnPropertyChanged(nameof(BrowsingInput));
    }
}
