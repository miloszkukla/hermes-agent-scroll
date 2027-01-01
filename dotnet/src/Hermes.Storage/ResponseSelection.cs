using System.Text;
using Hermes.Context;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed record CopyResponse(int Number, string Text)
{
    public const int MaxTextBytes = 1024 * 1024;

    public override string ToString() => $"Assistant response {Number}";
}

public sealed partial class SessionStore
{
    private const int CopyCandidates = 1024, CopyScanBytes = 8 * 1024 * 1024;
    private const string CopyRows = """
        FROM messages INDEXED BY assistant_responses
        WHERE session_id=$id AND visible=1 AND role='assistant' AND summary_for IS NULL
        """;

    /// <summary>Select one committed response from the private display history, without changing the chat.</summary>
    public CopyResponse ResponseForCopy(string id, int? number = null) => Read<CopyResponse>(tx =>
    {
        if (number <= 0) throw new ArgumentOutOfRangeException(nameof(number), "Response numbers start at 1.");
        using var session = Command(tx, """
            SELECT 1 FROM sessions WHERE id=$id AND profile=$profile AND archived=0
                AND NOT EXISTS(SELECT 1 FROM api_managed WHERE session_id=$id)
            """, ("id", id), ("profile", Profile));
        if (session.ExecuteScalar() == null) throw Missing();

        // Numbered selection counts even blank tool-call rows. Bare selection
        // skips those and failed replies in SQL, before reading any text bytes.
        var order = number.HasValue ? "ORDER BY id" :
            "AND is_error=0 AND octet_length(content)>0 ORDER BY id DESC";
        using var select = Command(tx, $"""
            SELECT id,octet_length(content) {CopyRows} {order} LIMIT $limit OFFSET $offset
            """, ("id", id), ("limit", number.HasValue ? 1 : CopyCandidates + 1), ("offset", (number ?? 1) - 1));
        using var rows = select.ExecuteReader();
        int remaining = CopyScanBytes, candidates = 0;
        while (rows.Read())
        {
            long sequence = rows.GetInt64(0), length = rows.GetInt64(1);
            if (length > CopyResponse.MaxTextBytes)
                throw new InvalidOperationException("The selected assistant response exceeds the 1 MiB copy limit.");
            if (++candidates > CopyCandidates || length > remaining)
                throw new InvalidOperationException("The latest response search reached its limit. Use /copy NUMBER.");
            remaining -= (int)length;
            string text = CopyText(tx, sequence, (int)length);
            if (string.IsNullOrWhiteSpace(text))
            {
                if (number.HasValue) throw new InvalidOperationException("That assistant response has no text to copy.");
                continue;
            }
            if (!number.HasValue && IsFailureNotice(text.Trim())) continue;
            if (text.Contains('\0'))
                throw new InvalidOperationException("That assistant response contains a null character and cannot be copied.");
            return new(number ?? ResponseCount(tx, id, sequence), text);
        }
        if (number.HasValue)
        {
            int count = ResponseCount(tx, id, long.MaxValue);
            if (count > 0) throw new ArgumentOutOfRangeException(nameof(number), $"Choose a response from 1 to {count}.");
        }
        throw new InvalidOperationException("No assistant response with copyable text is available.");
    });

    private static int ResponseCount(SqliteTransaction tx, string id, long through)
    {
        using var count = Command(tx, $"SELECT COUNT(*) {CopyRows} AND id<=$through", ("id", id), ("through", through));
        return checked((int)(long)count.ExecuteScalar()!);
    }

    private static string CopyText(SqliteTransaction tx, long sequence, int length)
    {
        if (length == 0) return "";
        using var field = new SqliteBlob(tx.Connection!, "messages", "content", sequence, true);
        byte[] bytes = new byte[length];
        field.ReadExactly(bytes);
        string text;
        try { text = AttachedContext.Original(SideText.GetString(bytes)); }
        catch (DecoderFallbackException)
        {
            throw new InvalidOperationException("The selected assistant response contains invalid UTF-8.");
        }
        int marker = text.IndexOf("--- Attached Context ---", StringComparison.Ordinal);
        return InlineReasoning.ForClipboard(marker < 0 ? text : text[..marker]);
    }

    // Main also recognizes its exact historical boundary messages before the
    // failed_turn display kind was present. A real answer quoting one survives.
    private static bool IsFailureNotice(string text) => text is
        "*[interrupted]*" or "[response interrupted]" or "[interrupt: no assistant output for this turn]" or
        "Your request was not processed. Send it again if you still want me to carry it out." or
        "This turn did not complete. Some actions may already have run; verify their effects before resending." or
        "An automated delivery was interrupted and was not run again. Some actions may already have run; verify their effects." or
        "An earlier request in this chat was interrupted before Hermes finished it. It will not be run again. It may have partly run: check what it did before you send it again. The conversation is not paused, so your next message runs normally." or
        "Hermes restarted before it finished your last message, so that request was stopped and will not be run again. It may have partly run: check what it did before you send it again. The conversation is not paused, so your next message runs normally.";
}
