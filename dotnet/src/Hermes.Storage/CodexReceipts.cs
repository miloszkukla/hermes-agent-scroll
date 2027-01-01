using System.Runtime.CompilerServices;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

internal sealed class CodexReceipt;

public sealed partial class SessionStore
{
    internal const string CodexOrigin = "Codex app-server";
    private const string CodexPrefix = "codex-app-server/";
    private readonly ConditionalWeakTable<CodexReceipt, CodexCharge> _codexReceipts = new();
    private sealed record CodexCharge(string Id, long Created, long Sequence, string Ticket, int Day, string Model);

    private static void CodexReceiptSchema(SqliteTransaction tx)
    {
        using var schema = Command(tx, """
            CREATE TABLE IF NOT EXISTS codex_dispatches (
                session_id TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
                sequence INTEGER NOT NULL CHECK(sequence>0),
                ticket TEXT CHECK(ticket IS NULL OR length(ticket)=32),
                PRIMARY KEY(session_id,sequence)
            ) STRICT, WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS usage_codex_unknown (
                session_id TEXT NOT NULL,
                day INTEGER NOT NULL CHECK(day BETWEEN 0 AND 3652058),
                model TEXT NOT NULL CHECK(octet_length(model) BETWEEN 18 AND 145),
                requests INTEGER NOT NULL CHECK(requests>0),
                PRIMARY KEY(session_id,day,model),
                FOREIGN KEY(session_id,day,model) REFERENCES usage_by_day(session_id,day,model) ON DELETE CASCADE
            ) STRICT, WITHOUT ROWID;
            """);
        schema.ExecuteNonQuery();
    }

    private static bool ValidCodexId(string? model) => model is { Length: > 0 and <= 128 } &&
        char.IsAsciiLetterOrDigit(model[0]) && !model.StartsWith("sk-", StringComparison.OrdinalIgnoreCase) &&
        model.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

    private static InvalidOperationException CodexChanged() =>
        new("The private Codex turn changed or was already dispatched. Start a new chat.");

    // Imported request and cache counts can be larger than any individual
    // session's input total. Check their profile sums independently.
    private bool FitsCodexCounters(SqliteTransaction tx, long requests, long cached)
    {
        using var sums = Command(tx, """
            SELECT COALESCE(sum(u.requests),0),COALESCE(sum(u.cached_tokens),0)
            FROM usage_by_day u JOIN sessions s ON s.id=u.session_id WHERE s.profile=$profile
            """, ("profile", Profile));
        using var row = sums.ExecuteReader();
        return row.Read() && row.GetInt64(0) <= long.MaxValue - requests && row.GetInt64(1) <= long.MaxValue - cached;
    }

    // A committed reservation counts even when the process dies before receiving a reply.
    // The local marker refers to a sequence but never blocks deletion or a rewind.
    internal CodexReceipt BeginCodexRequest(LiveBoundary expected, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(expected);
        token.ThrowIfCancellationRequested();
        return Write(tx =>
        {
            token.ThrowIfCancellationRequested();
            string id = expected.SessionId;
            if (expected is not { Workspace: null, Queued: false, Automatic: false, LastSequence: > 0, Route: { } route } ||
                !ValidCodexId(expected.Model) || route.Origin != CodexOrigin ||
                !Guid.TryParseExact(route.Id, "N", out var guid) || guid == Guid.Empty ||
                ReadLiveBoundary(tx, id) != expected)
                throw CodexChanged();

            var day = DateOnly.FromDateTime(DateTime.UtcNow);
            string model = CodexPrefix + expected.Model;
            string ticket = Guid.NewGuid().ToString("N");
            using var reserve = Command(tx, """
                INSERT INTO codex_dispatches(session_id,sequence,ticket)
                SELECT session_id,id,$ticket FROM messages
                WHERE id=$seq AND session_id=$id AND active=1 AND visible=1 AND role='user' AND is_error=0
                    AND summary_for IS NULL AND tool_calls IS NULL AND tool_call_id IS NULL AND tool_name IS NULL
                    AND attachments IS NULL AND reasoning IS NULL AND octet_length(content) BETWEEN 1 AND 131072
                    AND length(trim(content,char(9,10,11,12,13,32)))>0
                    AND NOT EXISTS(SELECT 1 FROM mixture_prompts WHERE message_id=$seq)
                    AND NOT EXISTS(SELECT 1 FROM prompt_revisions WHERE session_id=$id)
                ON CONFLICT(session_id,sequence) DO NOTHING
                """, ("id", id), ("seq", expected.LastSequence), ("ticket", ticket));
            if (reserve.ExecuteNonQuery() != 1) throw CodexChanged();
            if (!FitsCodexCounters(tx, 1, 0))
                throw new InvalidOperationException("This profile cannot record another Codex request.");
            RecordUsage(tx, id, day, model, 0, 0, 0, 1);
            RecordUnknownCodex(tx, id, day, model, 1);
            var receipt = new CodexReceipt();
            _codexReceipts.Add(receipt, new(id, expected.CreatedAt.UtcTicks, expected.LastSequence, ticket,
                day.DayNumber, model));
            token.ThrowIfCancellationRequested();
            return receipt;
        });
    }

    // Only the owner of the in-memory ticket can settle the matching durable reservation.
    // A route change or archive after dispatch does not cancel the original usage charge.
    internal bool SettleCodexRequest(CodexReceipt receipt, TokenUsage usage)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        ArgumentNullException.ThrowIfNull(usage);
        if (!_codexReceipts.TryGetValue(receipt, out var charge)) return false;
        return Write(tx =>
        {
            using var consume = Command(tx, """
                UPDATE codex_dispatches SET ticket=NULL
                WHERE session_id=$id AND sequence=$seq AND ticket=$ticket
                    AND EXISTS(SELECT 1 FROM sessions WHERE id=$id AND profile=$profile AND created=$created)
                    AND NOT EXISTS(SELECT 1 FROM api_managed WHERE session_id=$id)
                """, ("id", charge.Id), ("seq", charge.Sequence), ("ticket", charge.Ticket),
                ("profile", Profile), ("created", charge.Created));
            if (consume.ExecuteNonQuery() != 1) return false;
            if (usage.InputTokens < 0 || usage.OutputTokens < 0 || usage.CachedTokens < 0 ||
                usage.Tier != null || !FitsLedger(tx, usage) ||
                usage.CachedTokens > 0 && !FitsCodexCounters(tx, 0, usage.CachedTokens)) return false;

            using var totals = Command(tx, """
                UPDATE sessions SET input_tokens=input_tokens+$input,output_tokens=output_tokens+$output
                WHERE id=$id AND profile=$profile;
                UPDATE usage_by_day SET input_tokens=input_tokens+$input,output_tokens=output_tokens+$output,
                    cached_tokens=cached_tokens+$cached
                WHERE session_id=$id AND day=$day AND model=$model;
                DELETE FROM usage_codex_unknown
                WHERE session_id=$id AND day=$day AND model=$model AND requests=1;
                UPDATE usage_codex_unknown SET requests=requests-1
                WHERE session_id=$id AND day=$day AND model=$model AND requests>1
                """, ("input", usage.InputTokens), ("output", usage.OutputTokens), ("cached", usage.CachedTokens),
                ("id", charge.Id), ("profile", Profile), ("day", charge.Day), ("model", charge.Model));
            if (totals.ExecuteNonQuery() != 3) throw CodexChanged();
            return true;
        });
    }

    private static void RecordUnknownCodex(SqliteTransaction tx, string id, DateOnly day, string model, long requests)
    {
        using var insert = Command(tx, """
            INSERT INTO usage_codex_unknown(session_id,day,model,requests) VALUES($id,$day,$model,$requests)
            ON CONFLICT(session_id,day,model) DO UPDATE SET requests=requests+excluded.requests
            """, ("id", id), ("day", day.DayNumber), ("model", model), ("requests", requests));
        insert.ExecuteNonQuery();
    }

    private long UnknownCodexUsage(SqliteTransaction tx, DateOnly? from, DateOnly? through, string? sessionId)
    {
        using var select = Command(tx, """
            SELECT COALESCE(sum(c.requests),0) FROM usage_codex_unknown c JOIN sessions s ON s.id=c.session_id
            WHERE s.profile=$profile AND ($id IS NULL OR s.id=$id) AND c.day BETWEEN $from AND $through
            """, ("profile", Profile), ("id", sessionId), ("from", from?.DayNumber ?? 0),
            ("through", through?.DayNumber ?? DateOnly.MaxValue.DayNumber));
        return (long)select.ExecuteScalar()!;
    }
}
