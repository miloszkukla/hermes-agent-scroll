using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    // Share the same writer-side checks at provider admission and at publication.
    private GoalEntry? RequireGoalDraftBoundary(SqliteTransaction tx, LiveBoundary expected,
        long revision, long goalRevision)
    {
        if (expected is not { Queued: false, Automatic: false } ||
            ReadLiveBoundary(tx, expected.SessionId) != expected ||
            MixtureRevision(tx, expected.SessionId) != revision)
            throw GoalChanged();
        var current = ReadGoal(tx, expected.SessionId);
        if ((current?.Goal.Revision ?? 0) != goalRevision || current?.Goal.Status == GoalStatus.Running)
            throw GoalChanged();
        return current;
    }

    internal SessionGoal PublishGoalContract(LiveBoundary expected, long revision, long goalRevision,
        string objective, IReadOnlyList<string> criteria, int maxTurns, GoalContract? contract,
        bool replace, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(criteria);
        return Write(tx =>
        {
            token.ThrowIfCancellationRequested();
            var current = RequireGoalDraftBoundary(tx, expected, revision, goalRevision);
            var proposed = replace
                ? NewGoal(expected.SessionId, objective, maxTurns, criteria, contract)
                : EditedGoal(current ?? throw GoalChanged(), objective, criteria, maxTurns, contract);
            var saved = SaveGoal(tx, current, new(proposed)).Goal;
            token.ThrowIfCancellationRequested();
            return saved;
        });
    }

    // A snapshot taken with no goal must expire even if another writer creates and then
    // clears one. Existing goals already have a new AUTOINCREMENT revision at each step.
    private static void MarkGoalCreated(SqliteTransaction tx, string id)
    {
        using var mark = Command(tx, """
            INSERT INTO mixture_revisions(session_id,revision) VALUES($id,1)
            ON CONFLICT(session_id) DO UPDATE SET revision=revision+1 WHERE revision<9223372036854775807
            """, ("id", id));
        if (mark.ExecuteNonQuery() != 1) throw GoalChanged();
    }
}
