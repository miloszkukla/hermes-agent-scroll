using Hermes.Context;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.History;

internal sealed partial class HistorySearch
{
    private string Link(string id) =>
        profile.Length <= 80 && profile.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') && Clean(profile) == profile
            ? $"@session:{profile}/{id}" : $"@session:{id}";

    private object Meta(HistoryHeader session, int cap) => new
    {
        title = HistoryText.Clip(Clean(session.Title), cap),
        started_at = session.Created, last_active = session.Updated,
        parent_session_id = session.Parent, lineage_root = Root(session.Id)
    };

    private static string Summary(HistoryMessage first, HistoryMessage last)
    {
        static string Text(HistoryMessage row) => HistoryText.Preview(row.Content ?? "[Large message omitted]");
        return first.Id == last.Id ? Text(first) : Text(first) + " … " + Text(last);
    }

    private static object Shape(HistoryMessage row, int cap, long? anchor = null, int match = 0)
    {
        var selected = anchor == row.Id;
        if (row.Role == "tool" && !selected)
            cap = Math.Min(cap, 1_500);
        var text = row.Content ?? "[Large message omitted]";
        return new
        {
            id = row.Id, role = row.Role, content = HistoryText.Clip(text, cap, selected ? match : 0),
            automatic_goal = row.Role == "user" && StandingGoalPrompt.IsAutomatic(text) ? true : (bool?)null,
            timestamp = row.Timestamp, anchor = selected ? true : (bool?)null,
            compacted = row.Compacted ? true : (bool?)null,
            content_truncated = row.Content == null || text.Length > cap ? true : (bool?)null
        };
    }

    private object Discovery(Match entry, int cap)
    {
        var hit = entry.Hit;
        var session = hit.Session;
        var view = entry.Window;
        var title = Clean(session.Title);
        var anchor = hit.Message ?? view.Rows[0];
        var full = entry.Full && cap >= 120;
        var rows = full ? view.Rows : [anchor];
        var before = view.Before + (full ? 0 : view.Rows.FindIndex(row => row.Id == anchor.Id));
        var after = view.Total - before - rows.Count;
        var summary = Summary(entry.First.FirstOrDefault() ?? view.Rows[0], entry.Last.LastOrDefault() ?? view.Rows[^1]);
        return new
        {
            session_id = session.Id, link = Link(session.Id), title = HistoryText.Clip(title, cap),
            when = session.Created, parent_session_id = session.Parent, lineage_root = Root(session.Id),
            matched_role = hit.Message?.Role ?? "title", match_message_id = anchor.Id,
            snippet = HistoryText.Clip(hit.Message?.Content ?? title, Math.Min(320, cap), hit.Index),
            detail = full ? "full" : "compact", message_count = view.Total, messages_before = before, messages_after = after,
            summary = full ? HistoryText.Clip(summary, cap) : null,
            bookend_start = full ? entry.First.Select(row => Shape(row, Math.Min(cap, 1_200))) : null,
            messages = rows.Select(row => Shape(row, Math.Min(cap, 4_000), anchor.Id, hit.Message == null ? 0 : hit.Index)),
            bookend_end = full ? entry.Last.Select(row => Shape(row, Math.Min(cap, 1_200))) : null
        };
    }

    private ToolResult Results(Match[] matches, HistoryHeader? session, bool relaxed) => Fit(cap => new
    {
        success = true, mode = session == null ? "discover" : "search_session",
        session_id = session?.Id, count = matches.Length, relaxed,
        detail = request.Full ? "full" : "adaptive",
        results = matches.Select(item => Discovery(item, cap)),
        message = matches.Length == 0 ? "No matches in the selected history. Try fewer terms or a wider date range." :
            relaxed ? "No all-term match. Showing conversations that contain any of the search terms." : null
    });

    // Rebuild the projection at smaller content sizes instead of cutting serialized JSON or losing an anchor.
    private ToolResult Fit(Func<int, object> project)
    {
        foreach (var cap in new[] { 8_000, 4_000, 2_000, 1_000, 500, 250, 120, 60, 30, 16 })
        {
            token.ThrowIfCancellationRequested();
            var json = SessionSearch.Json(project(cap));
            if (json.Length <= 24_000)
                return new(json);
        }
        throw new HistoryError("The history result exceeds the output budget. Use a smaller limit or window.");
    }
}
