using Hermes.Context;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.History;

internal sealed partial class HistorySearch(SessionStore.HistoryReader database, string profile,
    SearchRequest request, IReadOnlyList<string> secrets, CancellationToken token)
{
    private sealed record Hit(HistoryHeader Session, HistoryMessage? Message, int Index);
    private sealed record Window(List<HistoryMessage> Rows, int Total, int Before, int After);
    private sealed record Match(Hit Hit, Window Window, HistoryMessage[] First, HistoryMessage[] Last, bool Full);

    private readonly Dictionary<string, string?> _parents = new(StringComparer.Ordinal);
    private readonly HashSet<string> _excluded = new(StringComparer.Ordinal);

    internal ToolResult Run()
    {
        foreach (var id in request.Excluded)
            _excluded.Add(Root(id));

        var session = request.SessionId == null ? null : database.Session(request.SessionId) ??
            throw new HistoryError("That conversation is unavailable in this profile or time range.");
        if (request.Terms == null)
            return session == null ? Browse() : Transcript(session);

        var terms = request.Terms;
        var hits = Find(terms, session);
        var relaxed = false;
        if (session == null && hits.Count == 0 && terms.Relax() is { } alternative)
        {
            hits = Find(alternative, null);
            relaxed = true;
        }

        var matches = hits.Select((hit, index) => Hydrate(hit, index == 0 || request.Full)).ToArray();
        return Results(matches, session, relaxed);
    }

    private string Clean(string text)
    {
        var clean = HistoryText.Clean(text, secrets);
        return request.Summarize ? RecallSummary.RedactPersonal(clean) : clean;
    }

    private HistoryMessage Clean(HistoryMessage message)
    {
        if (message.Content == null) return message;
        var text = request.Summarize && message.Role == "user" ? AttachedContext.Original(message.Content) : message.Content;
        return message with { Content = Clean(text) };
    }

    private string[] Lineage(string id)
    {
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (string? item = id; item != null; item = _parents[item])
        {
            token.ThrowIfCancellationRequested();
            if (ids.Count == 64 || !seen.Add(item))
                throw new HistoryError("This conversation has an unusually deep or inconsistent parent chain.");
            ids.Add(item);
            if (!_parents.ContainsKey(item))
                _parents[item] = database.Session(item, ignoreTime: true)?.Parent;
        }
        return ids.ToArray();
    }

    private string Root(string id) => Lineage(id)[^1];

    private List<Hit> Find(SearchTerms terms, HistoryHeader? session)
    {
        var searchIn = session == null ? null : request.IncludeLineage ? Lineage(session.Id) : new[] { session.Id };
        var hits = new List<Hit>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // A title is evidence for discovery, never for a role-specific or in-session message search.
        if (session == null && request.Scope.Users && request.Scope.Assistants)
        {
            foreach (var header in database.SessionsByDate(terms.Positives, request.Sort == "oldest"))
            {
                var index = terms.Index(Clean(header.Title));
                if (index >= 0)
                {
                    seen.Add(header.Id);
                    hits.Add(new(header, null, index));
                }
            }
        }

        foreach (var (header, row) in database.Matches(terms.Positives, request.Sort, searchIn))
        {
            if (row.Content == null || seen.Contains(header.Id))
                continue;
            var clean = Clean(row);
            var index = terms.Index(clean.Content!);
            if (index < 0)
                continue;
            hits.Add(new(header, clean, index));
            if (session == null)
                seen.Add(header.Id);
            else if (hits.Count == request.Limit)
                break;
        }
        if (session != null)
            return hits;

        // Native branches carry copies of the shared prefix. Keep one owner and its real message id.
        var order = request.Sort switch
        {
            "oldest" => hits.OrderBy(hit => hit.Session.Created),
            "newest" => hits.OrderByDescending(hit => hit.Session.Created),
            _ => hits.AsEnumerable()
        };
        var families = new HashSet<string>(_excluded, StringComparer.Ordinal);
        return order.Where(hit => families.Add(Root(hit.Session.Id))).Take(request.Limit).ToList();
    }

    private Window Around(string id, long anchor, int radius)
    {
        var rows = database.Slice(id, radius + 1, reverse: true, pivot: anchor);
        if (rows.Count == 0 || rows[^1].Id != anchor)
            throw new HistoryError("That anchor is unavailable. Use a message id from this session and the same role filter.");
        if (radius != 0)
            rows.AddRange(database.Slice(id, radius, pivot: anchor));
        var before = database.Count(id, rows[0].Id);
        var total = database.Count(id);
        return new(rows.Select(Clean).ToList(), total, before, total - before - rows.Count);
    }

    private Match Hydrate(Hit hit, bool full)
    {
        var id = hit.Session.Id;
        var pivot = hit.Message?.Id ?? database.Slice(id, 1)[0].Id;
        var window = Around(id, pivot, full ? request.Window : 0);
        HistoryMessage[] first = full && window.Before > 0
            ? database.Slice(id, Math.Min(window.Before, 3)).Select(Clean).ToArray() : [];
        HistoryMessage[] last = full && window.After > 0
            ? database.Slice(id, Math.Min(window.After, 3), reverse: true).Select(Clean).ToArray() : [];
        return new(hit, window, first, last, full);
    }

    private ToolResult Browse()
    {
        var summaries = new List<(HistoryHeader Header, int Count, string Preview)>();
        var candidates = database.SessionsByDate(null, request.Sort == "oldest").ToArray();
        foreach (var header in candidates)
        {
            if (_excluded.Contains(Root(header.Id)))
                continue;
            var first = database.Slice(header.Id, 1).Select(Clean).Single();
            var last = database.Slice(header.Id, 1, reverse: true).Select(Clean).Single();
            summaries.Add((header, database.Count(header.Id), Summary(first, last)));
            if (summaries.Count == request.Limit)
                break;
        }

        return Fit(cap => new
        {
            success = true, mode = "browse", count = summaries.Count,
            results = summaries.Select(item => new
            {
                session_id = item.Header.Id, link = Link(item.Header.Id), title = HistoryText.Clip(Clean(item.Header.Title), cap),
                started_at = item.Header.Created, last_active = item.Header.Updated, message_count = item.Count,
                parent_session_id = item.Header.Parent, lineage_root = Root(item.Header.Id),
                preview = HistoryText.Clip(item.Preview, cap)
            })
        });
    }

    private ToolResult Transcript(HistoryHeader session)
    {
        var id = session.Id;
        if (request.Anchor is { } anchor)
        {
            var window = Around(id, anchor, request.Window);
            return Fit(cap => new
            {
                success = true, mode = "scroll", session_id = id, link = Link(id), session_meta = Meta(session, cap),
                around_message_id = anchor, window = request.Window, messages_before = window.Before,
                messages_after = window.After, message_count = window.Total,
                messages = window.Rows.Select(row => Shape(row, cap, anchor)),
                hint = "Use the first or last message id to move the window."
            });
        }

        var total = database.Count(id);
        var rows = database.Slice(id, Math.Min(30, total));
        if (total > 30)
        {
            rows.RemoveRange(20, 10);
            rows.AddRange(database.Slice(id, 10, reverse: true));
        }
        var messages = rows.Select(Clean).ToArray();
        return Fit(cap => new
        {
            success = true, mode = "read", session_id = id, link = Link(id), session_meta = Meta(session, cap),
            message_count = total, truncated = total > rows.Count,
            summary = messages.Length == 0 ? null : HistoryText.Clip(Summary(messages[0], messages[^1]), cap),
            messages = messages.Select(row => Shape(row, Math.Min(cap, 2_000))),
            message = total > 30 ? "First 20 and last 10 shown. Use around_message_id to read the middle." :
                total == 0 ? "No visible messages within this scope. Live rows from the current chat are excluded." : null
        });
    }
}
