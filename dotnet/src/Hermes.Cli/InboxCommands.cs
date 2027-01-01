using Hermes.Context;
using Hermes.Routines;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private sealed record InboxEntry(string Id, string RoutineId, string RoutineName, RoutineRunStatus Status,
        DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, bool Manual, bool Unread, string? SessionId,
        string? Output, string? Error);

    private InboxEntry InboxResult(RoutineRun run)
    {
        string? session = run.SessionId is { Length: > 0 } id &&
            _host.Store.Get(id) is { Archived: false } row && row.Id == id ? id : null;
        return new(run.Id, run.RoutineId, SecretRedactor.Redact(run.RoutineName), run.Status, run.StartedAt,
            run.FinishedAt, run.Manual, run.Unread, session,
            run.Output == null ? null : SecretRedactor.Redact(run.Output),
            run.Error == null ? null : SecretRedactor.Redact(run.Error));
    }

    private static string InboxText(InboxEntry entry)
    {
        string state = entry.Unread ? "*" : " ";
        string body = entry.Error ?? entry.Output ?? "";
        string title = $"{state} {entry.Id}  {entry.StartedAt:u}  {entry.Status}  {entry.RoutineName}";
        return body.Length == 0 ? title : title + "\n  " + body.ReplaceLineEndings("\n  ");
    }

    private int InboxCommand()
    {
        void Check(params string[] allowed)
        {
            foreach (string key in _args.Keys)
                if (key is not ("home" or "profile" or "format" or "json" or "quiet") && !allowed.Contains(key))
                    throw new ArgumentException($"Unsupported inbox option --{key}.");
            if (_args.Get("format") is not (null or "text" or "json"))
                throw new ArgumentException("Choose text or JSON output for the inbox.");
            if (_args.At(3) != null)
                throw new ArgumentException("Supply only one inbox run ID.");
        }

        string? runId = _args.At(2);
        var routines = _host.Routines;
        if (_args.Action == "inbox")
        {
            if (runId != null)
            {
                Check();
                return ShowInbox(runId);
            }
            Check("unread", "routine", "status", "limit", "offset", "query");
            RoutineRunStatus? status = null;
            if (_args.Get("status") is { } raw)
            {
                if (!Enum.TryParse<RoutineRunStatus>(raw, true, out var value) ||
                    !Enum.IsDefined(value) || !value.ToString().Equals(raw, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Choose a routine result status such as succeeded, failed, cancelled or interrupted.");
                status = value;
            }
            return ShowInbox(null, _args.Has("unread"), _args.Get("routine"), status,
                _args.Number("limit") ?? 100, _args.Number("offset") ?? 0, _args.Get("query"));
        }

        if (_args.Action == "read" && _args.Has("all"))
        {
            Check("all", "routine");
            if (runId != null) throw new ArgumentException("Choose one run ID or --all.");
            int changed = routines.MarkAllRead(_args.Get("routine"));
            return Print(new { changed, unreadCount = routines.UnreadCount() }, $"Marked {changed} results as read.");
        }
        Check();
        if (string.IsNullOrWhiteSpace(runId))
            throw new ArgumentException("Supply an inbox run ID to mark as read or unread.");
        bool read = _args.Action == "read";
        if (!routines.MarkRead(runId, read))
            throw new KeyNotFoundException("No matching inbox result.");
        return Print(new { id = runId, unread = !read, unreadCount = routines.UnreadCount() },
            read ? "Marked as read." : "Marked as unread.");
    }

    private int ShowInbox(string? runId, bool unreadOnly = false, string? routineId = null, RoutineRunStatus? status = null,
        int limit = 100, int offset = 0, string? query = null)
    {
        var routines = _host.Routines;
        if (runId != null)
        {
            var item = InboxResult(routines.GetInboxItem(runId) ?? throw new KeyNotFoundException("No matching inbox result."));
            string link = item.SessionId == null ? "" : "\nSession in this profile  •  " + item.SessionId;
            return Print(item, InboxText(item) + link);
        }
        var items = routines.Inbox(unreadOnly, routineId, status, limit, offset, query).Select(InboxResult).ToArray();
        int unreadCount = routines.UnreadCount();
        string heading = $"Routine inbox  •  {unreadCount} unread";
        return Print(new { unreadCount, items }, string.Join('\n', items.Select(InboxText).Prepend(heading)));
    }
}
