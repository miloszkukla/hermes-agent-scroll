using System.Globalization;

namespace Hermes.Routines;

public sealed partial class RoutineScheduler
{
    /// <summary>Check all retained links, including active and silent runs missing from the inbox.</summary>
    public bool IsRoutineSession(string sessionId) =>
        RoutineExecution.ValidSession(sessionId) && _store.Read(db => db.IsRoutineSession(sessionId));

    /// <summary>A read-only preflight. Suggest repeats the check under the profile's writer lock.</summary>
    public bool CanSuggest(string dedupKey)
    {
        string key = SuggestionData.Field(dedupKey, 256);
        return _store.Read(db => db.CanSuggest(key));
    }

    /// <summary>Offer one private draft without registering a task or starting a model.</summary>
    public RoutineSuggestion? Suggest(string title, string description, string source, string dedupKey, RoutineDraft draft)
    {
        SuggestionData.CheckDraft(draft, source);
        var (definition, _) = Validate(draft);
        var data = new SuggestionData(Guid.NewGuid().ToString("N"), _clock.GetUtcNow(),
            SuggestionData.Field(title, 200), SuggestionData.Field(description, 4096, multiline: true, empty: true),
            source, SuggestionData.Field(dedupKey, 256), definition);
        data.Check();
        var proposal = new RoutineSuggestion(_store, data);
        return _store.Write(db => db.Offer(proposal) ? proposal : null);
    }

    public IReadOnlyList<RoutineSuggestion> Suggestions() => _store.Read(db => db.Suggestions(_store));

    /// <summary>Resolve once for display. Pass that exact object, never a position, to the decision APIs.</summary>
    public RoutineSuggestion? FindSuggestion(string reference)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);
        string text = reference.Trim();
        var pending = Suggestions();
        if (RoutineExecution.ValidSession(text)) return pending.FirstOrDefault(item => item.Id == text);
        if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int index))
            return index > 0 && index <= pending.Count ? pending[index - 1] : null;
        var matches = pending.Where(item => string.Equals(item.Title, text, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches.Length <= 1 ? matches.FirstOrDefault() :
            throw new InvalidOperationException("Several suggestions have this title. Choose a suggestion by ID.");
    }

    private void CheckProposal(RoutineSuggestion expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (expected.Owner != _store) throw StaleSuggestion();
    }

    private static InvalidOperationException StaleSuggestion() =>
        new("This suggestion has changed or was already decided. Review the current list.");

    public bool DismissSuggestion(RoutineSuggestion expected)
    {
        CheckProposal(expected);
        return _store.Write(db => db.Resolve(expected, null));
    }

    /// <summary>Find a retained receipt by exact suggestion ID, including after the job was deleted.</summary>
    public string? AcceptedRoutineId(string suggestionId) => RoutineExecution.ValidSession(suggestionId)
        ? _store.Read(db => db.AcceptedRoutineId(suggestionId)) : null;

    public IReadOnlyList<string> AcceptedSuggestionIds() => _store.Read(db => db.AcceptedSuggestionIds());

    /// <summary>Clear the reviewed accepted set only. No pending item, dismissal or job is affected.</summary>
    public int ClearAcceptedSuggestions(IReadOnlyList<string> expectedIds)
    {
        ArgumentNullException.ThrowIfNull(expectedIds);
        if (expectedIds.Count > SuggestionData.HistoryLimit)
            throw new ArgumentException("Invalid accepted suggestion list.", nameof(expectedIds));
        var snapshot = expectedIds.ToArray();
        return _store.Write(db => db.ClearAccepted(snapshot));
    }
}
