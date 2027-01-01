using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Hermes.SessionServer;

internal sealed partial class SessionAuthority
{
    const int InboxWindow = 200;

    Dictionary<string, string>? PickerUnread()
    {
        try
        {
            return _apiJobs?.Inbox(limit: InboxWindow).Where(item => item.Unread && item.SessionId != null)
                .ToDictionary(item => item.SessionId!, item => item.Id);
        }
        catch (Exception ex) when (ex is IOException or SqliteException or UnauthorizedAccessException)
        {
            // An unavailable job store should not prevent ordinary chat navigation.
            return null;
        }
    }

    object Inbox(JsonElement p)
    {
        p.Allow("profile", "limit");
        long limit = p.Number("limit", 50);
        if (limit is 0 or > InboxWindow) throw new RpcFault("invalid_params");
        if (_apiJobs == null) throw new RpcFault("inbox_unavailable");

        // A stored chat ID alone is not authority. Require a matching API-side
        // execution receipt as well as today's workspace and registry membership.
        var rows = _apiJobs.Inbox(limit: InboxWindow)
            .Where(item => item.SessionId is { } id && _registry.JobRunId(id) == item.Id).ToArray();
        return new
        {
            items = rows.Take((int)limit).Select(item => new
            {
                session_id = item.SessionId, job_id = item.RoutineId, job_name = item.RoutineName,
                delivered_at = Wire.Seconds(item.FinishedAt!.Value), preview = item.Output ?? item.Error ?? "",
                unread = item.Unread, running = false
            }),
            unread_count = rows.Count(item => item.Unread)
        };
    }

    object ReadInbox(JsonElement p)
    {
        p.Allow("profile", "session_id", "read");
        var id = p.Require("session_id");
        bool read = p.Flag("read", true);
        if (_apiJobs == null) throw new RpcFault("inbox_unavailable");
        if (_registry.JobRunId(id) is not { } run || !_apiJobs.MarkRead(run, read, id))
            throw new RpcFault("not_found", -32004);
        return new { session_id = id, unread = !read };
    }
}
