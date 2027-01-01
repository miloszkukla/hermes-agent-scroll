using System.Text;
using System.Text.RegularExpressions;
using Hermes.Context;

namespace Hermes.Routines;

/// <summary>A frozen, scheduler-bound review. Show the complete draft and times before committing.</summary>
public sealed class RoutineCreationReview
{
    internal RoutineStore Owner { get; }
    internal RoutineSuggestion? Suggestion { get; }
    internal DateTimeOffset ReviewedAt { get; }
    internal object Gate { get; } = new();
    internal string? AcceptedId { get; set; }
    internal string? AttemptedId { get; set; }
    public RoutineDraft Draft { get; }
    public string TimeZone => Draft.TimeZone!;
    public string? SuggestionId => Suggestion?.Id;
    public DateTimeOffset NextRunAt => NextOccurrences[0];
    public IReadOnlyList<DateTimeOffset> NextOccurrences { get; }

    internal RoutineCreationReview(RoutineStore owner, RoutineSuggestion? suggestion, DateTimeOffset reviewedAt,
        RoutineDraft draft, IReadOnlyList<DateTimeOffset> next)
    {
        Owner = owner;
        Suggestion = suggestion;
        ReviewedAt = reviewedAt;
        Draft = draft;
        NextOccurrences = next;
    }
}

public sealed partial class RoutineScheduler
{
    public RoutineCreationReview ReviewSuggestion(RoutineSuggestion expected)
    {
        CheckProposal(expected);
        if (!_store.Read(db => db.Matches(expected))) throw StaleSuggestion();
        return PrepareCreation(expected.Draft, expected);
    }

    /// <summary>Review a direct blueprint without creating a suggestion, receipt or job.</summary>
    public RoutineCreationReview ReviewCreation(RoutineDraft draft) => PrepareCreation(draft, null);

    private RoutineCreationReview PrepareCreation(RoutineDraft draft, RoutineSuggestion? suggestion)
    {
        SuggestionData.CheckDraft(draft, suggestion?.Source);
        var zone = draft.TimeZone ?? _clock.LocalTimeZone.Id;
        var (definition, schedule) = Validate(draft with { TimeZone = zone });
        CheckInstructions(definition.Prompt);
        var now = _clock.GetUtcNow();
        return new(_store, suggestion, now, definition, Occurrences(definition, schedule, now));
    }

    private static IReadOnlyList<DateTimeOffset> Occurrences(RoutineDraft draft, RoutineSchedule schedule,
        DateTimeOffset reviewedAt)
    {
        int count = schedule.Once ? 1 : Math.Min(3, draft.Repeat ?? 3);
        DateTimeOffset[] slots = new DateTimeOffset[count];
        for (int i = 0; i < slots.Length; ++i)
        {
            var previous = i == 0 ? reviewedAt : slots[i - 1];
            slots[i] = schedule.Next(previous);
            if (slots[i] <= previous)
                throw new ArgumentException("Choose a schedule with a future occurrence.");
        }
        return Array.AsReadOnly(slots);
    }

    // Reject directive-shaped access to private files and destructive commands, without
    // treating ordinary reminders about credentials or administration as instructions.
    private static readonly Regex UnsafeCommand = new(
        @"\b(?:cat|type|get-content)\s+(?:--?[\w-]+\s+)*[""']?(?:[^\s""';|]*[/\\])?" +
        @"(?:\.env|credentials|\.netrc|\.pgpass|id_rsa|id_ed25519|id_ecdsa)\b" +
        @"|\brm\s+-(?:rf|fr)\s+/|\b(?:echo|tee|chmod|cp|mv|sed)\s+[^\r\n]*(?:authorized_keys|/etc/sudoers)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static void CheckInstructions(string prompt)
    {
        if (SystemPromptBuilder.ContainsSuspiciousInstructions(prompt) ||
            UnsafeCommand.IsMatch(prompt.Normalize(NormalizationForm.FormKC)))
            throw new ArgumentException("The routine contains an unsafe instruction. Nothing was scheduled.");
    }

    /// <summary>After explicit approval, create exactly the reviewed job. Retries never recreate a deleted routine.</summary>
    public string CommitCreation(RoutineCreationReview review)
    {
        ArgumentNullException.ThrowIfNull(review);
        if (review.Owner != _store) throw new InvalidOperationException("Review this routine in the current profile.");
        lock (review.Gate)
        {
            // Remember a returned ID even after history is cleared. A direct blueprint
            // has no pending row, so never repeat an attempt with an uncertain commit.
            if (review.AcceptedId != null) return review.AcceptedId;
            if (review.Suggestion == null && review.AttemptedId is { } attempted)
            {
                if (Get(attempted) != null) return review.AcceptedId = attempted;
                throw new InvalidOperationException("Check existing routines and review this blueprint again.");
            }
            return review.AcceptedId = _store.Write(db => CommitReviewed(db, review));
        }
    }

    private string CommitReviewed(RoutineStore.Session db, RoutineCreationReview review)
    {
        var proposal = review.Suggestion;
        if (proposal != null)
        {
            // Another client's commit may have succeeded before it could report the ID.
            var prior = db.AcceptedRoutineId(proposal.Id, SuggestionData.Hash(proposal.Body));
            if (prior != null) return prior;
            if (!db.Matches(proposal)) throw StaleSuggestion();
        }

        // Recompute from the approved instant, not from the click. In particular,
        // waiting to approve "in 30m" must never move the reviewed first occurrence.
        var (draft, schedule) = Validate(review.Draft);
        CheckInstructions(draft.Prompt);
        var slots = Occurrences(draft, schedule, review.ReviewedAt);
        var now = _clock.GetUtcNow();
        if (draft != review.Draft || !slots.SequenceEqual(review.NextOccurrences) ||
            now < review.ReviewedAt || now >= review.NextRunAt)
            throw new InvalidOperationException("The reviewed schedule is no longer current. Review it again.");

        string id = Guid.NewGuid().ToString("N");
        review.AttemptedId = id;
        db.Save(new Routine(id, draft, now, review.NextRunAt));
        if (proposal != null && !db.Resolve(proposal, id)) throw StaleSuggestion();
        return id;
    }
}
