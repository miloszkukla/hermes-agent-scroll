using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hermes.Context;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

internal sealed record ReplySource(DatabaseIdentity Database, LiveBoundary Chat, long Revision,
    long Sequence, long Timestamp, string Author, byte[] Digest);
internal sealed record ReplyWrite(ReplySource Source, int Start, int Length, string Excerpt);

public sealed partial class SessionStore
{
    internal const int ReplySourceBytes = 65536;

    private static void ReplySchema(SqliteTransaction tx)
    {
        using var ddl = Command(tx, """
            CREATE TABLE IF NOT EXISTS reply_quotes(
                message_id INTEGER PRIMARY KEY REFERENCES messages(id) ON DELETE CASCADE,
                source_id INTEGER NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
                author TEXT NOT NULL CHECK(author IN ('user','assistant')),
                excerpt TEXT NOT NULL CHECK(octet_length(excerpt) BETWEEN 1 AND 960),
                source_start INTEGER NOT NULL CHECK(source_start BETWEEN 0 AND 65535),
                source_length INTEGER NOT NULL CHECK(source_length BETWEEN 1 AND 65536),
                source_hash BLOB NOT NULL CHECK(length(source_hash)=32),
                CHECK(source_id>0 AND source_id<message_id)
            ) STRICT;
            """);
        ddl.ExecuteNonQuery();
    }

    private const string EligibleQuote = """
        m.visible=1 AND m.summary_for IS NULL AND m.role IN ('user','assistant') AND m.is_error=0
        AND m.tool_name IS NULL AND m.tool_call_id IS NULL AND COALESCE(m.tool_calls,'[]')='[]'
        AND COALESCE(m.attachments,'[]')='[]'
        AND octet_length(m.content) BETWEEN 1 AND 65536
        AND NOT EXISTS(SELECT 1 FROM mixture_prompts WHERE message_id=m.id)
        AND NOT EXISTS(SELECT 1 FROM interrupted_messages WHERE message_id=m.id)
        """;

    // Match the exact, full visible source. The token never carries attachment bytes or hidden thoughts.
    internal ReplySource CaptureQuote(string id, ChatMessage source) => Read(tx =>
    {
        var chat = ReadLiveBoundary(tx, id) ?? throw Missing();
        if (chat.Automatic || chat.Queued) throw ChangedQuote();
        var (role, body, timestamp, revision) = QuoteBody(tx, id, source.Sequence);
        if (source.Role != role || source.Content != body || source.Timestamp?.UtcTicks != timestamp)
            throw ChangedQuote();
        return new ReplySource(_identity, chat, revision, source.Sequence, timestamp, role,
            QuoteDigest(id, source.Sequence, timestamp, role, body));
    });

    private byte[] QuoteDigest(string id, long source, long timestamp, string author, string body) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"{_identity.Device:X16}{_identity.FileId:X16}\n{Profile}\n{id}\n{source}\n{timestamp}\n{author}\n{body}")));

    private static byte[] HeaderDigest(byte[] digest, long reply, int start, int length) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"{Convert.ToHexString(digest)}\n{reply}\n{start}\n{length}")));

    private static InvalidOperationException ChangedQuote() =>
        new("The private chat or quoted message changed. Select the quotation again.");

    private static (string Role, string Body, long Timestamp, long Revision) QuoteBody(
        SqliteTransaction tx, string id, long sequence)
    {
        using var select = Command(tx, $"""
            SELECT m.role,m.content,m.timestamp,
                COALESCE((SELECT revision FROM prompt_revisions WHERE session_id=$id),0)
            FROM messages m WHERE m.session_id=$id AND m.id=$sequence AND {EligibleQuote}
            """, ("id", id), ("sequence", sequence));
        using var row = select.ExecuteReader();
        if (!row.Read()) throw ChangedQuote();
        return (row.GetString(0), row.GetString(1), row.GetInt64(2), row.GetInt64(3));
    }

    internal string ReviewQuote(ReplySource source, long? activeSequence) => Read(tx =>
    {
        var current = ReadLiveBoundary(tx, source.Chat.SessionId) ?? throw ChangedQuote();
        var expected = activeSequence.HasValue ? source.Chat with { LastSequence = activeSequence.Value } : source.Chat;
        if (current != expected) throw ChangedQuote();
        return CheckQuoteSource(tx, source);
    });

    private string CheckQuoteSource(SqliteTransaction tx, ReplySource source)
    {
        var (role, body, timestamp, revision) = QuoteBody(tx, source.Chat.SessionId, source.Sequence);
        if (source.Database != _identity || source.Revision != revision || source.Timestamp != timestamp ||
            source.Author != role || !source.Digest.AsSpan().SequenceEqual(
                QuoteDigest(source.Chat.SessionId, source.Sequence, timestamp, role, body)))
            throw ChangedQuote();
        return body;
    }

    private void SaveQuote(SqliteTransaction tx, string id, ReplyWrite quote, ChatMessage user)
    {
        var source = quote.Source;
        if (source.Chat.SessionId != id || user.Role != "user" || user.Sequence <= source.Sequence)
            throw ChangedQuote();
        string body = CheckQuoteSource(tx, source);
        if (quote.Start < 0 || quote.Length < 1 || quote.Start > body.Length - quote.Length ||
            ReplyExcerpt(body.AsSpan(quote.Start, quote.Length)) != quote.Excerpt) throw ChangedQuote();
        using var insert = Command(tx, """
            INSERT INTO reply_quotes(message_id,source_id,author,excerpt,source_start,source_length,source_hash)
            VALUES($message,$source,$author,$excerpt,$start,$length,$hash)
            """, ("message", user.Sequence), ("source", source.Sequence), ("author", source.Author),
            ("excerpt", quote.Excerpt), ("start", quote.Start), ("length", quote.Length),
            ("hash", HeaderDigest(source.Digest, user.Sequence, quote.Start, quote.Length)));
        insert.ExecuteNonQuery();
    }

    internal static bool IsQuoteBody(string author, string body) =>
        author == "user" ? ReferenceEquals(HumanPrompt.Text(body, false), body) && CompactionRecovery.Genuine(body) :
        author == "assistant" && InlineReasoning.ForTranscript(body, default) == body;

    // The desktop renders one line of at most 240 UTF-16 units. Do not cut an emoji in half.
    internal static string ReplyExcerpt(ReadOnlySpan<char> selected)
    {
        var line = new StringBuilder(241);
        bool gap = false;
        foreach (char c in selected)
        {
            if (char.IsWhiteSpace(c)) { gap = line.Length > 0; continue; }
            if (gap) line.Append(' ');
            gap = false;
            line.Append(c);
            if (line.Length <= 240) continue;
            line.Length = char.IsHighSurrogate(line[238]) ? 238 : 239;
            return line.Append('…').ToString();
        }
        return line.ToString();
    }

    // Page-local display projection, deliberately absent from normal transcript and model reads.
    internal IReadOnlyList<(long Message, long Source, string Author, string Excerpt)> QuoteRows(
        string id, IReadOnlyList<long> messageIds) => Read(tx =>
    {
        var found = new List<(long, long, string, string)>();
        using var select = Command(tx, $"""
            SELECT q.message_id,q.source_id,q.author,q.excerpt,q.source_start,q.source_length,q.source_hash,m.content,m.timestamp
            FROM reply_quotes q JOIN messages t ON t.id=q.message_id JOIN messages m ON m.id=q.source_id
            JOIN sessions s ON s.id=t.session_id AND s.id=m.session_id
            WHERE s.id=$id AND s.profile=$profile AND NOT EXISTS(SELECT 1 FROM api_managed WHERE session_id=s.id)
                AND q.message_id IN (SELECT value FROM json_each($ids))
                AND t.visible=1 AND t.role='user' AND t.summary_for IS NULL AND COALESCE(t.attachments,'[]')='[]'
                AND m.role=q.author AND {EligibleQuote}
            """, ("id", id), ("profile", Profile), ("ids", JsonSerializer.Serialize(messageIds)));
        using var row = select.ExecuteReader();
        while (row.Read())
        {
            long reply = row.GetInt64(0), source = row.GetInt64(1);
            string author = row.GetString(2), body = row.GetString(7);
            int start = row.GetInt32(4), length = row.GetInt32(5);
            var digest = QuoteDigest(id, source, row.GetInt64(8), author, body);
            if (start < 0 || length < 1 || start > body.Length - length ||
                !HeaderDigest(digest, reply, start, length).AsSpan().SequenceEqual((byte[])row.GetValue(6)) ||
                !IsQuoteBody(author, body) ||
                ReplyExcerpt(body.AsSpan(start, length)) != row.GetString(3)) continue;
            found.Add((reply, source, author, row.GetString(3)));
        }
        return found;
    });
}
