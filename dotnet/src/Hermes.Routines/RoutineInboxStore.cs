using Microsoft.Data.Sqlite;

namespace Hermes.Routines;

internal sealed partial class RoutineStore
{
    internal sealed partial class Session
    {
        private const string RunFields =
            "SELECT r.id, r.routine_id, r.scheduled_at, r.started_at, r.finished_at, r.status, r.manual, ";
        private const string Metadata = ", r.missed_count, i.routine_name, i.session_id, i.unread";
        private const string FullRun = RunFields + "r.output, r.error" + Metadata;
        private const string Preview = RunFields + "substr(r.output, 1, 640), substr(r.error, 1, 640)" + Metadata;
        private const string Filed = """
             FROM routine_inbox i
             JOIN routine_runs r ON r.id = i.run_id
             JOIN routines j ON j.id = r.routine_id
             WHERE i.delivered_at IS NOT NULL AND i.delivered_at = r.finished_at
              AND r.status IN ('Succeeded', 'Failed', 'Interrupted', 'Cancelled')
            """;

        private static List<RoutineRun> ReadRuns(SqliteCommand command)
        {
            using var reader = command.ExecuteReader();
            List<RoutineRun> result = [];
            while (reader.Read())
            {
                var status = Enum.Parse<RoutineRunStatus>(reader.GetString(5));
                var finished = Time(reader, 4);
                string? session = Text(reader, 11);
                result.Add(new RoutineRun(
                    reader.GetString(0), reader.GetString(1), Time(reader, 2), Time(reader, 3)!.Value, finished,
                    status, reader.GetBoolean(6), Text(reader, 7), Text(reader, 8), reader.GetInt32(9))
                {
                    RoutineName = Text(reader, 10) ?? "",
                    SessionId = finished.HasValue && status is not (RoutineRunStatus.Running or RoutineRunStatus.Missed)
                        && RoutineExecution.ValidSession(session) ? session : null,
                    Unread = !reader.IsDBNull(12) && reader.GetBoolean(12)
                });
            }
            return result;
        }

        internal bool LinkSession(string runId, string sessionId)
        {
            // A late callback, an already linked conversation, or a stale owner
            // cannot reassign an existing result to a different chat.
            using var command = Command("""
                UPDATE OR IGNORE routine_inbox SET session_id = $session
                WHERE run_id = $id AND session_id IS NULL AND delivered_at IS NULL
                    AND EXISTS (SELECT 1 FROM routine_runs WHERE id = $id AND status = 'Running')
                """, ("$id", runId), ("$session", sessionId));
            return command.ExecuteNonQuery() == 1;
        }

        private RoutineRun FileResult(RoutineRun run)
        {
            // Also covers recovery of an active run from a previous schema.
            bool visible = RoutineInbox.Visible(run.Status, run.Output);
            string label = run.RoutineName.Length == 0 ? RoutineInbox.Label(Get(run.RoutineId).Name) : run.RoutineName;
            using var command = Command("""
                INSERT INTO routine_inbox (run_id, routine_name, delivered_at, unread)
                VALUES ($id, $name, $end, $unread)
                ON CONFLICT(run_id) DO UPDATE SET delivered_at = excluded.delivered_at, unread = excluded.unread
                RETURNING session_id
                """, ("$id", run.Id), ("$name", label), ("$end", visible ? run.FinishedAt?.UtcTicks : null),
                ("$unread", visible));
            string? session = command.ExecuteScalar() as string;
            return run with
            {
                RoutineName = label, Unread = visible, SessionId = RoutineExecution.ValidSession(session) ? session : null
            };
        }

        internal List<RoutineRun> Inbox(bool unread, string? routineId, RoutineRunStatus? status, int limit, int offset,
            string? query)
        {
            string sql = Preview + Filed;
            if (unread)
                sql += " AND i.unread = 1";
            if (routineId != null)
                sql += " AND r.routine_id = $routine";
            if (status.HasValue)
                sql += " AND r.status = $status";
            if (query != null)
            {
                // A literal, case-insensitive search also works on non-ASCII text and
                // never treats user-supplied %, _, quotes or operators as patterns.
                db.CreateFunction("inbox_has", (string? text) => text?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);
                sql += " AND (inbox_has(i.routine_name) OR inbox_has(r.output) OR inbox_has(r.error))";
            }
            using var command = Command(sql + " ORDER BY i.delivered_at DESC, i.ordinal DESC LIMIT $limit OFFSET $offset",
                ("$limit", limit), ("$offset", offset));
            if (routineId != null)
                command.Parameters.AddWithValue("$routine", routineId);
            if (status.HasValue)
                command.Parameters.AddWithValue("$status", status.Value.ToString());
            return ReadRuns(command);
        }

        internal RoutineRun? GetInboxItem(string runId)
        {
            using var command = Command(FullRun + Filed + " AND i.run_id = $id", ("$id", runId));
            return ReadRuns(command).SingleOrDefault();
        }

        internal int UnreadCount()
        {
            using var command = Command("SELECT count(*)" + Filed + " AND i.unread = 1");
            return Convert.ToInt32(command.ExecuteScalar());
        }

        internal bool MarkRead(string runId, bool read, string? expectedSessionId)
        {
            using var command = Command("UPDATE routine_inbox SET unread = $unread WHERE run_id IN (SELECT i.run_id" +
                Filed + " AND i.run_id = $id AND ($chat IS NULL OR i.session_id = $chat))",
                ("$unread", !read), ("$id", runId), ("$chat", expectedSessionId));
            return command.ExecuteNonQuery() == 1;
        }

        internal int MarkAllRead(string? routineId)
        {
            using var command = Command("UPDATE routine_inbox SET unread = 0 WHERE run_id IN (SELECT i.run_id" +
                Filed + " AND i.unread = 1" + (routineId == null ? "" : " AND r.routine_id = $routine") + ")");
            if (routineId != null)
                command.Parameters.AddWithValue("$routine", routineId);
            return command.ExecuteNonQuery();
        }
    }
}
