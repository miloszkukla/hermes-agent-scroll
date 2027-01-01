namespace Hermes.Routines;

internal sealed partial class RoutineStore
{
    internal sealed partial class Session
    {
        internal bool IsRoutineSession(string sessionId)
        {
            using var command = Command("SELECT 1 FROM routine_inbox WHERE session_id=$id", ("$id", sessionId));
            return command.ExecuteScalar() is 1L;
        }

        internal bool CanSuggest(string key)
        {
            using var command = Command("""
                SELECT NOT EXISTS (SELECT 1 FROM routine_suggestions WHERE key_hash=$key)
                    AND (SELECT count(*) FROM routine_suggestions WHERE resolved IS NULL) < $limit
                """, ("$key", SuggestionData.Hash(key)), ("$limit", SuggestionData.PendingLimit));
            return command.ExecuteScalar() is 1L;
        }

        internal bool Offer(RoutineSuggestion suggestion)
        {
            // The caller holds an immediate writer transaction across the capacity check and insert.
            if (!CanSuggest(suggestion.DedupKey)) return false;
            using var command = Command("""
                INSERT INTO routine_suggestions(id, key_hash, stamp, body) VALUES ($id, $key, $stamp, $body)
                """, ("$id", suggestion.Id), ("$key", SuggestionData.Hash(suggestion.DedupKey)),
                ("$stamp", SuggestionData.Hash(suggestion.Body)), ("$body", suggestion.Body));
            return command.ExecuteNonQuery() == 1;
        }

        internal IReadOnlyList<RoutineSuggestion> Suggestions(RoutineStore owner)
        {
            using var command = Command("""
                SELECT id, key_hash, stamp, CASE WHEN length(CAST(body AS BLOB)) <= 196608 THEN body END
                FROM routine_suggestions WHERE resolved IS NULL ORDER BY ordinal LIMIT $limit
                """, ("$limit", SuggestionData.PendingLimit + 1));
            using var reader = command.ExecuteReader();
            List<RoutineSuggestion> pending = [];
            while (reader.Read())
            {
                if (pending.Count == SuggestionData.PendingLimit || reader.IsDBNull(3))
                    throw new InvalidDataException("Invalid stored routine suggestions.");
                pending.Add(SuggestionData.Read(owner, reader.GetString(0), reader.GetString(1),
                    reader.GetString(2), reader.GetString(3)));
            }
            return pending;
        }

        private const string MatchesProposal = """
            WHERE id=$id AND key_hash=$key AND stamp=$stamp AND body=$body AND resolved IS NULL
            """;

        internal bool Matches(RoutineSuggestion expected)
        {
            using var command = Command("SELECT 1 FROM routine_suggestions " + MatchesProposal,
                ("$id", expected.Id), ("$key", SuggestionData.Hash(expected.DedupKey)),
                ("$stamp", SuggestionData.Hash(expected.Body)), ("$body", expected.Body));
            return command.ExecuteScalar() is 1L;
        }

        internal bool Resolve(RoutineSuggestion expected, string? routineId)
        {
            // Remove the private draft immediately. The digest identifies retries without
            // retaining prompt, folder, title or deduplication text. Deleting a routine
            // does not delete this receipt or make a previous approval a new request.
            using var resolve = Command($"""
                UPDATE routine_suggestions
                SET body=NULL, routine_id=$routine,
                    resolved=(SELECT COALESCE(max(resolved), 0)+1 FROM routine_suggestions)
                {MatchesProposal}
                """, ("$routine", routineId), ("$id", expected.Id),
                ("$key", SuggestionData.Hash(expected.DedupKey)), ("$stamp", SuggestionData.Hash(expected.Body)),
                ("$body", expected.Body));
            if (resolve.ExecuteNonQuery() != 1) return false;

            using var trim = Command("""
                DELETE FROM routine_suggestions WHERE ordinal IN (
                    SELECT ordinal FROM routine_suggestions WHERE resolved IS NOT NULL
                    ORDER BY resolved DESC LIMIT -1 OFFSET $limit)
                """, ("$limit", SuggestionData.HistoryLimit));
            trim.ExecuteNonQuery();
            return true;
        }

        internal string? AcceptedRoutineId(string id, string? stamp = null)
        {
            using var command = Command("""
                SELECT routine_id FROM routine_suggestions
                WHERE id=$id AND resolved IS NOT NULL AND ($stamp IS NULL OR stamp=$stamp)
                """, ("$id", id), ("$stamp", stamp));
            if (command.ExecuteScalar() is not string routineId) return null;
            return RoutineExecution.ValidSession(routineId) ? routineId :
                throw new InvalidDataException("Invalid routine suggestion receipt.");
        }

        internal IReadOnlyList<string> AcceptedSuggestionIds()
        {
            using var command = Command("""
                SELECT id FROM routine_suggestions WHERE routine_id IS NOT NULL
                ORDER BY resolved DESC LIMIT $limit
                """, ("$limit", SuggestionData.HistoryLimit + 1));
            using var reader = command.ExecuteReader();
            List<string> ids = [];
            while (reader.Read())
            {
                if (ids.Count == SuggestionData.HistoryLimit || !RoutineExecution.ValidSession(reader.GetString(0)))
                    throw new InvalidDataException("Invalid routine suggestion history.");
                ids.Add(reader.GetString(0));
            }
            return ids;
        }

        internal int ClearAccepted(IReadOnlyList<string> expected)
        {
            if (!AcceptedSuggestionIds().SequenceEqual(expected))
                throw new InvalidOperationException("The accepted suggestions changed. Review the list again.");
            using var command = Command("DELETE FROM routine_suggestions WHERE routine_id IS NOT NULL");
            return command.ExecuteNonQuery();
        }
    }
}
