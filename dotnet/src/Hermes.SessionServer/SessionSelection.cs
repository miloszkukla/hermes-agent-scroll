using System.Globalization;
using System.Text;
using System.Text.Json;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.SessionServer;

internal sealed record SessionPick(ApiPickerRow Row, string Source, long Revision, long Generation, bool Admitted);

public sealed partial class ApiSessionRegistry
{
    // Called with Gate held. Join only the bounded projection returned by the profile store,
    // checking registry membership and the *original* workspace before exposing any row.
    internal IEnumerable<SessionPick> Picks(string? workspace, string? query = null, string? title = null,
        string? id = null, bool latest = false, bool includeArchived = false)
    {
        const int size = 200;
        for (int offset = 0; ; offset += size)
        {
            var page = _host.Store.ApiPicker(workspace, size, offset, query, title, id, latest, includeArchived);
            if (page.Count == 0) yield break;
            using var select = Command("""
                SELECT a.id,a.source,a.revision,a.generation,a.workspace,
                    EXISTS(SELECT 1 FROM admissions WHERE session_id=a.id)
                FROM api_sessions a WHERE a.id IN (SELECT value FROM json_each($ids))
                """, ("ids", JsonSerializer.Serialize(page.Select(s => s.Id))));
            var rows = new Dictionary<string, (string Source, long Revision, long Generation, string? Workspace, bool Admitted)>();
            using (var row = select.ExecuteReader())
                while (row.Read())
                    rows.Add(row.GetString(0), (row.GetString(1), row.GetInt64(2), row.GetInt64(3),
                        row.IsDBNull(4) ? null : row.GetString(4), row.GetBoolean(5)));
            foreach (var chat in page)
            {
                if (_blockedRewinds.Contains(chat.Id) || !rows.TryGetValue(chat.Id, out var item) ||
                    item.Workspace != chat.Workspace) continue;
                yield return new(chat, item.Source, item.Revision, item.Generation, item.Admitted);
            }
            if (page.Count < size) yield break;
        }
    }
}

internal sealed partial class SessionAuthority
{
    string SelectionToken(SessionPick pick) =>
        Wire.Digest(new { InstanceId, ProfileId, Epoch, pick });

    static int TitleNumber(string actual, string name)
    {
        actual = actual.Normalize();
        if (actual.Equals(name, StringComparison.OrdinalIgnoreCase)) return 0;
        return !name.Equals("Bot Chat", StringComparison.OrdinalIgnoreCase) &&
            actual.StartsWith(name + " #", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(actual.AsSpan(name.Length + 2), NumberStyles.None, CultureInfo.InvariantCulture, out int number) &&
            number > 0 ? number : -1;
    }

    static bool MatchesName(string actual, string name) => TitleNumber(actual, name) >= 0;

    static bool Interactive(SessionPick pick) => pick.Source is "api" or "gui" or "cli" or "tui" or "oneshot";

    SessionPick? Resolve(string name, bool includeArchived = false)
    {
        SessionPick? exact = null, continuation = null;
        bool duplicate = false, ambiguous = false;
        foreach (var pick in _registry.Picks(_workspace, title: name, includeArchived: includeArchived))
        {
            if (!Interactive(pick)) continue;
            if (pick.Row.Id == name) return pick;
            int number = TitleNumber(pick.Row.Title, name);
            if (!pick.Row.Named || number < 0) continue;
            if (number == 0)
            {
                duplicate = exact != null;
                exact = pick;
            }
            else if (continuation == null || pick.Row.CreatedAt > continuation.Row.CreatedAt)
            {
                // Main resolves the newest numbered continuation by creation date,
                // even when an older sibling has a higher suffix or was just pinned.
                ambiguous = false;
                continuation = pick;
            }
            else if (pick.Row.CreatedAt == continuation.Row.CreatedAt) ambiguous = true;
        }
        if (continuation == null ? duplicate : ambiguous ||
            TitleOccupied(continuation.Row.Title, continuation.Row.Id, includeArchived))
            throw new RpcFault("title_ambiguous");
        return continuation ?? exact;
    }

    bool TitleOccupied(string name, string? except = null, bool includeArchived = true) =>
        _registry.Picks(_workspace, title: name, includeArchived: includeArchived).Any(pick => Interactive(pick) &&
            pick.Row.Id != except && (pick.Row.Id == name ||
                pick.Row.Named && pick.Row.Title.Normalize().Equals(name, StringComparison.OrdinalIgnoreCase)));

    string AvailableName(string value, string? except = null)
    {
        string title = SessionTitles.Validate(value);
        return TitleOccupied(title, except) ? throw new RpcFault("title_conflict") : title;
    }

    string NextBranchName(string title)
    {
        int split = title.LastIndexOf(" #", StringComparison.Ordinal);
        if (split > 0 && TitleNumber(title, title[..split]) > 0) title = title[..split];
        string Candidate(int n)
        {
            string suffix = " #" + n.ToString(CultureInfo.InvariantCulture);
            return string.Concat(title.EnumerateRunes().Take(100 - suffix.Length)) + suffix;
        }
        int highest = 1;
        string prefix = string.Concat(title.EnumerateRunes().Take(88));
        foreach (var pick in _registry.Picks(_workspace, query: prefix, includeArchived: true))
        {
            if (!Interactive(pick)) continue;
            string actual = pick.Row.Title;
            int marker = actual.LastIndexOf(" #", StringComparison.Ordinal);
            if (marker > 0 && int.TryParse(actual.AsSpan(marker + 2), NumberStyles.None, CultureInfo.InvariantCulture,
                    out int number) && number > highest && actual.Equals(Candidate(number), StringComparison.OrdinalIgnoreCase))
                highest = number;
        }
        if (highest == int.MaxValue) throw new RpcFault("title_conflict");
        return AvailableName(Candidate(highest + 1));
    }

    object Resume(Viewer viewer, JsonElement p)
    {
        string? id = p.Text("session_id"), title = p.Text("title"), latest = p.Text("latest");
        string? selected = p.Text("selection_token"), workspace = p.Text("workspace", 4096);
        if ((id == null ? 0 : 1) + (title == null ? 0 : 1) + (latest == null ? 0 : 1) != 1 ||
            selected != null && id == null || workspace != null && latest == null)
            throw new RpcFault("invalid_params");
        if (title != null) id = Resolve(SessionTitles.Validate(title))?.Row.Id;
        if (latest != null)
        {
            if (latest is not ("cli" or "tui") || workspace != null && string.IsNullOrWhiteSpace(workspace))
                throw new RpcFault("invalid_params");
            // A native owner serves just one approved workspace. Never widen that boundary.
            id = _registry.Picks(_workspace, latest: true).FirstOrDefault(pick =>
                (latest == "cli" ? pick.Source is "cli" or "oneshot" : pick.Source == "tui") &&
                (pick.Row.MessageCount != 0 || pick.Admitted))?.Row.Id;
        }
        if (id == null) throw new RpcFault("not_found", -32004);
        if (selected != null && (_registry.Picks(_workspace, id: id).FirstOrDefault() is not { } current ||
            SelectionToken(current) != selected)) throw new RpcFault("selection_changed");
        return Mount(viewer, Find(id), p.Flag("omit_messages", false));
    }

    object List(JsonElement p)
    {
        var title = p.Text("title");
        var scope = p.Text("scope") ?? (title == null ? "live" : "stored");
        var limit = p.Number("limit", 200);
        var query = p.Text("query", 200);
        var cursor = p.Text("cursor");
        if (scope is not ("live" or "stored") || limit is 0 or > 500 ||
            title != null && (query != null || cursor != null || p.Text("scope") != null || p.Flag("picker", false)))
            throw new RpcFault("invalid_params");
        var key = Wire.Digest(new { InstanceId, ProfileId, Epoch, scope, query, limit, _workspace });
        var offset = ReadCursor(cursor, key);
        SessionPick[] page;
        if (title != null) page = Resolve(SessionTitles.Validate(title)) is { } exact ? [exact] : [];
        else
            page = _registry.Picks(_workspace, query)
                .Where(s => scope != "live" || Running(s.Row.Id) ||
                    _sessions.TryGetValue(s.Row.Id, out var state) && state.Subscriptions.Count > 0)
                .Skip(offset).Take((int)limit + 1).ToArray();
        var unread = page.Length > 0 ? PickerUnread() : null;
        var sessions = page.Take((int)limit).Select(s => new
        {
            session_id = s.Row.Id, id = s.Row.Id, title = s.Row.Title, model = _host.Settings.Model, source = s.Source,
            started_at = Wire.Seconds(s.Row.CreatedAt), last_active_at = Wire.Seconds(s.Row.UpdatedAt),
            message_count = s.Row.MessageCount, running = Running(s.Row.Id), pinned = s.Row.Pinned, cwd = s.Row.Workspace,
            unread = unread != null && unread.TryGetValue(s.Row.Id, out var run) && _registry.JobRunId(s.Row.Id) == run,
            selection_token = SelectionToken(s)
        }).ToArray();
        return new { scope, sessions, next_cursor = page.Length > limit ? Cursor(offset + (int)limit, key) : null };
    }
}
