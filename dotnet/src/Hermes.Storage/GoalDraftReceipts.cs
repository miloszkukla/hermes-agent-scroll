using System.Runtime.CompilerServices;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

internal sealed class GoalDraftReceipt;

public sealed partial class SessionStore
{
    // Only the issuing live store holds the capability. The database retains
    // ordinary aggregate usage, never the objective, response or a replay key.
    private sealed record DraftCharge(string Session, long Created, DateOnly Day, string Model, long Requests);
    private readonly ConditionalWeakTable<GoalDraftReceipt, DraftCharge> _draftReceipts = new();
    private static readonly TokenUsage UnconfirmedDraft = new(0, 0) { Tier = new("normal", null, true) };

    internal GoalDraftReceipt BeginGoalDraft(LiveBoundary expected, long revision, long goalRevision,
        string model, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(expected);
        token.ThrowIfCancellationRequested();
        if (expected.Route == null || !string.IsNullOrEmpty(expected.Model) && expected.Model != model)
            throw new InvalidOperationException("Review the current provider and model before drafting.");
        CheckParticipant(new(expected.Route, model));
        var charge = Write(tx =>
        {
            token.ThrowIfCancellationRequested();
            RequireGoalDraftBoundary(tx, expected, revision, goalRevision);
            if (!FitsCodexCounters(tx, 1, 0))
                throw new InvalidOperationException("This profile cannot record another request.");

            var day = DateOnly.FromDateTime(DateTime.UtcNow);
            var id = expected.SessionId;
            RecordUsage(tx, id, day, model, 0, 0, 0, 1);
            RecordTier(tx, id, day, model, UnconfirmedDraft, 1);
            using var read = Command(tx, """
                SELECT requests FROM usage_by_day WHERE session_id=$id AND day=$day AND model=$model
                """, ("id", id), ("day", day.DayNumber), ("model", model));
            long requests = (long)read.ExecuteScalar()!;
            token.ThrowIfCancellationRequested();
            return new DraftCharge(id, expected.CreatedAt.UtcTicks, day, model, requests);
        });
        var receipt = new GoalDraftReceipt();
        _draftReceipts.Add(receipt, charge);
        return receipt;
    }

    internal bool SettleGoalDraft(GoalDraftReceipt receipt, TokenUsage usage)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        // Consume even a malformed or partial report. A later callback cannot
        // change its interpretation or take another request's unknown count.
        if (!_draftReceipts.TryGetValue(receipt, out var charge) || !_draftReceipts.Remove(receipt)) return false;
        if (usage == null || usage.InputTokens < 0 || usage.OutputTokens < 0 || usage.CachedTokens < 0 ||
            usage.Tier is { } tier && (tier.Requested != "normal" || tier.UnknownUsage || tier.Reported == "unknown"))
            return false;
        string? reported = usage.Tier?.Reported;
        var completed = usage with { Tier = new("normal", string.IsNullOrEmpty(reported) ? null : reported) };
        if (!ValidTier(charge.Model, completed.Tier)) return false;

        // A later archive or model change does not change the dispatch day or
        // destination. Write also checks the physical database before commit.
        return Write(tx =>
        {
            if (!OwnsDraftCharge(tx, charge) || !FitsLedger(tx, completed) ||
                completed.CachedTokens > 0 && !FitsCodexCounters(tx, 0, completed.CachedTokens)) return false;

            // This is a reclassification of one zero-token request. Never change
            // daily request counts, other incomplete tokens or unrelated tiers.
            using var update = Command(tx, """
                UPDATE sessions SET input_tokens=input_tokens+$input,output_tokens=output_tokens+$output
                WHERE id=$id AND profile=$profile;
                UPDATE usage_by_day SET input_tokens=input_tokens+$input,output_tokens=output_tokens+$output,
                    cached_tokens=cached_tokens+$cached
                WHERE session_id=$id AND day=$day AND model=$model;
                DELETE FROM usage_service_tiers
                WHERE session_id=$id AND day=$day AND model=$model AND requested='normal' AND reported=''
                    AND incomplete=1 AND requests=1;
                UPDATE usage_service_tiers SET requests=requests-1
                WHERE session_id=$id AND day=$day AND model=$model AND requested='normal' AND reported=''
                    AND incomplete=1 AND requests>1
                """, ("input", completed.InputTokens), ("output", completed.OutputTokens), ("cached", completed.CachedTokens),
                ("id", charge.Session), ("profile", Profile), ("day", charge.Day.DayNumber), ("model", charge.Model));
            if (update.ExecuteNonQuery() != 3)
                throw new InvalidDataException("The draft usage totals could not be verified.");
            RecordTier(tx, charge.Session, charge.Day, charge.Model, completed, 1);
            return true;
        });
    }

    private bool OwnsDraftCharge(SqliteTransaction tx, DraftCharge charge)
    {
        // Daily request counts never decrease on settlement. A restored older
        // aggregate cannot be used to consume an unrelated incomplete request.
        using var select = Command(tx, """
            SELECT 1 FROM sessions s JOIN usage_by_day d ON d.session_id=s.id
            JOIN usage_service_tiers t ON t.session_id=d.session_id AND t.day=d.day AND t.model=d.model
            WHERE s.id=$id AND s.profile=$profile AND s.created=$created
                AND NOT EXISTS(SELECT 1 FROM api_managed WHERE session_id=s.id)
                AND d.day=$day AND d.model=$model AND d.requests>=$minimum
                AND t.requested='normal' AND t.reported='' AND t.incomplete=1
                AND (t.requests>1 OR (t.input_tokens=0 AND t.output_tokens=0 AND t.cached_tokens=0))
            """, ("id", charge.Session), ("profile", Profile), ("created", charge.Created),
            ("day", charge.Day.DayNumber), ("model", charge.Model), ("minimum", charge.Requests));
        return select.ExecuteScalar() != null;
    }
}
