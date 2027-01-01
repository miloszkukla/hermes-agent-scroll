using Microsoft.Data.Sqlite;

namespace Hermes.Backup;

public static partial class ProfileBackup
{
    // Keep billed requests, unknown counts and prompt provenance, but never a
    // provider binding. The destination contains no usable execution authority.
    private static void CopyMixtureReceipts(SqliteTransaction read, SqliteTransaction write,
        string sourceProfile, CancellationToken token)
    {
        long tables = Number(read, """
            SELECT count(*) FROM sqlite_schema WHERE type='table'
                AND name IN ('mixture_runs','mixture_requests','mixture_prompts')
            """);
        if (tables == 0) return;
        if (tables != 3) throw new InvalidDataException("A mixture accounting table is missing.");

        Copy("mixture_runs", """
            SELECT r.* FROM mixture_runs r JOIN sessions s ON s.id=r.session_id WHERE s.profile=$profile
            """);
        Copy("mixture_requests", """
            SELECT q.run_id,q.position,'','',q.model,q.started,q.status,q.input,q.output,q.cached
            FROM mixture_requests q JOIN mixture_runs r ON r.id=q.run_id
                JOIN sessions s ON s.id=r.session_id WHERE s.profile=$profile
            """);
        Copy("mixture_prompts", """
            SELECT p.message_id FROM mixture_prompts p JOIN messages m ON m.id=p.message_id
                JOIN sessions s ON s.id=m.session_id WHERE s.profile=$profile
            """);

        using var check = Query(write, """
            SELECT 1 FROM mixture_prompts p JOIN messages m ON m.id=p.message_id
                WHERE m.role<>'user' OR m.visible<>1 OR m.summary_for IS NOT NULL
            UNION ALL
            SELECT 1 FROM mixture_runs r LEFT JOIN mixture_requests q ON q.run_id=r.id
                GROUP BY r.id HAVING max(q.position)>r.advisors OR
                    (r.status=1 AND count(*) FILTER(WHERE q.status=1)<>r.advisors+1)
            UNION ALL
            SELECT 1 FROM mixture_requests q JOIN mixture_runs r ON r.id=q.run_id
                LEFT JOIN usage_by_day u ON u.session_id=r.session_id AND u.model=q.model AND u.day=q.started/864000000000
                GROUP BY r.session_id,q.model,q.started/864000000000 HAVING
                    u.requests IS NULL OR count(*)>u.requests OR sum(q.input)>u.input_tokens
                    OR sum(q.output)>u.output_tokens OR sum(q.cached)>u.cached_tokens
            LIMIT 1
            """);
        if (check.ExecuteScalar() != null) throw new InvalidDataException("Mixture receipts do not match this profile.");

        void Copy(string table, string sql)
        {
            using var select = Query(read, sql);
            select.Parameters.AddWithValue("$profile", sourceProfile);
            using var rows = select.ExecuteReader();
            var fields = Enumerable.Range(0, rows.FieldCount).Select(i => "$p" + i).ToArray();
            using var insert = Query(write, $"INSERT INTO {table} VALUES({string.Join(',', fields)})");
            foreach (var field in fields) insert.Parameters.AddWithValue(field, DBNull.Value);
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                for (int i = 0; i < fields.Length; i++) insert.Parameters[i].Value = rows.GetValue(i);
                insert.ExecuteNonQuery();
            }
        }
    }
}
