namespace Hermes.Storage;

public sealed partial class SessionStore
{
    /// <summary>Last assistant turn reviewed for memory and skills. Zero means no review yet.</summary>
    public (long Memory, long Skills) ReviewProgress(string id) => Read(tx =>
    {
        using var select = Command(tx, """
            SELECT COALESCE(r.memory,0), COALESCE(r.skills,0)
            FROM sessions s LEFT JOIN review_progress r ON r.session_id=s.id
            WHERE s.id=$id AND s.profile=$profile
            """, ("id", id), ("profile", Profile));
        using var row = select.ExecuteReader();
        if (!row.Read())
            throw Missing();
        return (row.GetInt64(0), row.GetInt64(1));
    });

    /// <summary>Advance each review independently. A later write from an older review cannot rewind progress.</summary>
    public void SaveReviewProgress(string id, long memory, long skills) => Write(tx =>
    {
        ArgumentOutOfRangeException.ThrowIfNegative(memory);
        ArgumentOutOfRangeException.ThrowIfNegative(skills);
        Require(tx, id);
        using var validate = Command(tx, """
            SELECT COUNT(*) FROM messages
            WHERE session_id=$id AND visible=1 AND role='assistant' AND (tool_calls IS NULL OR tool_calls='[]')
                AND id IN ($memory, $skills)
            """, ("id", id), ("memory", memory), ("skills", skills));
        int expected = (memory > 0 ? 1 : 0) + (skills > 0 && skills != memory ? 1 : 0);
        if ((long)validate.ExecuteScalar()! != expected)
            throw new ArgumentException("Choose a visible final assistant turn from this conversation.");
        using var upsert = Command(tx, """
            INSERT INTO review_progress(session_id, memory, skills) VALUES($id, $memory, $skills)
            ON CONFLICT(session_id) DO UPDATE SET memory=MAX(memory,excluded.memory), skills=MAX(skills,excluded.skills)
            """, ("id", id), ("memory", memory), ("skills", skills));
        upsert.ExecuteNonQuery();
    });
}
