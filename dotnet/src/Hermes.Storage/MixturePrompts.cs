using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    /// <summary>Ordinary retry must not replay a reviewed mixture as a regular chat prompt.</summary>
    public bool IsMixturePrompt(string id, long sequence) => Read(tx => IsMixturePrompt(tx, id, sequence));

    private bool IsMixturePrompt(SqliteTransaction tx, string id, long sequence)
    {
        using var check = Command(tx, """
            SELECT EXISTS(SELECT 1 FROM mixture_prompts WHERE message_id=m.id)
            FROM messages m JOIN sessions s ON s.id=m.session_id
            WHERE s.id=$id AND s.profile=$profile AND m.id=$sequence AND m.role='user'
                AND m.visible=1 AND m.summary_for IS NULL
                AND NOT EXISTS(SELECT 1 FROM api_managed WHERE session_id=s.id)
            """, ("id", id), ("profile", Profile), ("sequence", sequence));
        return check.ExecuteScalar() is long result ? result != 0 : throw PromptChanged();
    }

    // Both branch projections preserve the order of visible user messages. Their
    // new physical row IDs need independent provenance, never the parent's bill.
    private static void CopyMixturePrompts(SqliteTransaction tx, string id, string copy)
    {
        using var any = Command(tx, """
            SELECT 1 FROM messages m JOIN mixture_prompts p ON p.message_id=m.id WHERE m.session_id=$id LIMIT 1
            """, ("id", id));
        if (any.ExecuteScalar() == null) return;
        using var mark = Command(tx, """
            WITH prompts AS MATERIALIZED (
                SELECT session_id,id,row_number() OVER (PARTITION BY session_id ORDER BY id) AS ordinal
                FROM messages WHERE session_id IN ($id,$copy) AND role='user' AND visible=1 AND summary_for IS NULL
            )
            INSERT INTO mixture_prompts(message_id)
            SELECT child.id FROM prompts parent JOIN prompts child USING(ordinal)
            JOIN mixture_prompts p ON p.message_id=parent.id
            WHERE parent.session_id=$id AND child.session_id=$copy
            """, ("id", id), ("copy", copy));
        mark.ExecuteNonQuery();
    }
}
