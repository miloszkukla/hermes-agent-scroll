using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Gateway;

/// <summary>Opaque continuation bound to a single connection, search and page size.</summary>
public sealed class GatewaySessionCursor
{
    internal GatewaySessionCursor(object connection, string? query, int limit, string? next,
        ImmutableHashSet<string> cursors, ImmutableHashSet<string> ids, GatewaySession[] remaining) =>
        (Connection, Query, Limit, Next, Cursors, Ids, Remaining) =
            (connection, query, limit, next, cursors, ids, remaining);

    internal object Connection { get; }
    internal string? Query { get; }
    internal int Limit { get; }
    internal string? Next { get; }
    internal ImmutableHashSet<string> Cursors { get; }
    internal ImmutableHashSet<string> Ids { get; }
    internal GatewaySession[] Remaining { get; }
}

public sealed record GatewaySessionPage(IReadOnlyList<GatewaySession> Sessions, GatewaySessionCursor? NextCursor)
{
    public bool More => NextCursor != null;
}

public sealed partial class GatewayClient
{
    sealed record Pick(object Connection, string? Token, string? Title);
    readonly ConditionalWeakTable<GatewaySession, Pick> _picks = new();

    public bool SupportsExclusiveCreate => _connection is { IsOpen: true, NativeSelection: true };

    static InvalidOperationException StaleSelection() =>
        new("The selected conversation or its owner changed. Refresh the list and choose again.");

    static InvalidDataException InvalidSelection() =>
        new("The gateway returned an invalid session selection.");

    static string CreationSource(string source) => source is "gui" or "cli" or "tui" or "oneshot" ? source :
        throw new ArgumentException("Expected a GUI, CLI, TUI or one-shot source.", nameof(source));

    void CheckSelectionOwner(GatewayConnection connection)
    {
        if (connection != _connection || !connection.IsOpen) throw StaleSelection();
    }

    void CheckSelectionIdentity(GatewayConnection connection, JsonElement row)
    {
        CheckSelectionOwner(connection);
        var id = row.String("session_id");
        if (!SubagentWire.ValidId(id) || !DisplaySafe(id!) ||
            row.TryGetProperty("profile_id", out _) && row.String("profile_id") != ProfileId ||
            row.TryGetProperty("instance_id", out _) && row.String("instance_id") != InstanceId ||
            connection.NativeSelection && row.TryGetProperty("stored_session_id", out _) &&
                row.String("stored_session_id") != id)
            throw InvalidSelection();
    }

    GatewaySession PickSession(GatewayConnection connection, JsonElement row)
    {
        CheckSelectionIdentity(connection, row);
        var token = row.String("selection_token");
        if (row.Number("message_count") > int.MaxValue || row.String("title")?.Length > 4096 ||
            connection.NativeSelection && !SubagentWire.ValidId(token))
            throw InvalidSelection();
        var session = GatewayJson.Session(row);
        _picks.Add(session, new Pick(connection.MountIdentity, connection.NativeSelection ? token : null, row.String("title")));
        return session;
    }

    static JsonElement SessionRows(JsonElement result, string scope, int limit)
    {
        var rows = result.Get("sessions");
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > limit ||
            result.TryGetProperty("scope", out _) && result.String("scope") != scope)
            throw InvalidSelection();
        return rows;
    }

    /// <summary>At most one stored-page RPC per call. Main additionally supplies a separate live feed on the first page.</summary>
    public async Task<GatewaySessionPage> BrowseAsync(string? query = null, int limit = 50,
        GatewaySessionCursor? cursor = null, CancellationToken cancellationToken = default)
    {
        query = string.IsNullOrWhiteSpace(query) ? null : query.Trim();
        if (query?.Length > 200 || query != null && !DisplaySafe(query))
            throw new ArgumentOutOfRangeException(nameof(query), "Session search is limited to 200 visible characters.");
        if (limit is < 1 or > 200) throw new ArgumentOutOfRangeException(nameof(limit));
        cancellationToken.ThrowIfCancellationRequested();
        var connection = Connection;
        if (cursor != null && (cursor.Connection != connection.MountIdentity || cursor.Query != query || cursor.Limit != limit))
            throw StaleSelection();
        var loaded = new List<GatewaySession>(cursor?.Remaining ?? []);
        var ids = cursor?.Ids ?? ImmutableHashSet<string>.Empty;
        var cursors = cursor?.Cursors ?? ImmutableHashSet<string>.Empty;
        string? next = null;
        void Check() => CheckSelectionOwner(connection);
        void Append(JsonElement rows, bool localFilter)
        {
            foreach (var row in rows.EnumerateArray())
            {
                var item = PickSession(connection, row);
                if (ids.Contains(item.Id) || localFilter && query != null &&
                    !item.Title.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                    !item.Id.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                if (ids.Count >= 20000)
                    throw new InvalidOperationException("Narrow the session search before reading more pages.");
                loaded.Add(item);
                ids = ids.Add(item.Id);
            }
        }
        if (cursor == null && !connection.NativeSelection)
        {
            var live = await connection.RequestAsync("session.list",
                new { scope = "live", limit = 200, picker = _picker ? true : (bool?)null },
                cancellationToken, Check).ConfigureAwait(false);
            Append(SessionRows(live, "live", 200), true);
        }
        if (cursor == null || cursor.Next != null)
        {
            var stored = await connection.RequestAsync("session.list",
                new { scope = "stored", limit, picker = _picker ? true : (bool?)null, query, cursor = cursor?.Next },
                cancellationToken, Check).ConfigureAwait(false);
            Append(SessionRows(stored, "stored", limit), false);
            if (stored.Get("next_cursor").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            {
                next = stored.Require("next_cursor");
                if (next.Length > 4096 || next.Any(char.IsControl) || cursors.Contains(next))
                    throw new InvalidDataException("Invalid or repeated gateway session list cursor.");
                if (cursors.Count >= 999 || ids.Count >= 20000)
                    throw new InvalidOperationException("Narrow the session search before reading more pages.");
                cursors = cursors.Add(next);
            }
        }
        Check();
        var ordered = loaded.OrderByDescending(row => row.IsPinned).ThenByDescending(row => row.LastActiveAt).ToArray();
        var more = next != null || ordered.Length > limit
            ? new GatewaySessionCursor(connection.MountIdentity, query, limit, next, cursors, ids, ordered.Skip(limit).ToArray())
            : null;
        return new(Array.AsReadOnly(ordered.Take(limit).ToArray()), more);
    }

    static bool MatchesName(string? actual, string name) =>
        actual != null && (string.Equals(actual, name, StringComparison.OrdinalIgnoreCase) ||
            name != "Bot Chat" && actual.StartsWith(name + " #", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(actual.AsSpan(name.Length + 2), NumberStyles.None, CultureInfo.InvariantCulture, out int number) &&
            number > 0);

    /// <summary>Ask the owner to resolve an ID or a title, including the latest numbered continuation.</summary>
    public async Task<GatewaySession?> ResolveSessionAsync(string name, CancellationToken cancellationToken = default)
    {
        name = SessionTitles.Validate(name);
        var connection = Connection;
        var result = await connection.RequestAsync("session.list", new { title = name },
            cancellationToken, () => CheckSelectionOwner(connection)).ConfigureAwait(false);
        CheckSelectionOwner(connection);
        var rows = SessionRows(result, "stored", 1);
        if (rows.GetArrayLength() == 0) return null;
        var row = rows[0];
        var selected = PickSession(connection, row);
        if (selected.Id != name && row.String("id") != name &&
            !MatchesName(row.String("title"), name) && !MatchesName(row.String("root_title"), name))
            throw InvalidSelection();
        return selected;
    }

    static int RequestedPage(GatewayConnection connection, int pageLimit)
    {
        if (pageLimit is < 0 or > 500) throw new ArgumentOutOfRangeException(nameof(pageLimit));
        return connection.TranscriptPaging ? pageLimit : 0;
    }

    /// <summary>Open an exact row obtained on this connection. The owner never resolves the displayed label again.</summary>
    public Task<GatewaySnapshot> OpenSessionAsync(GatewaySession selected, CancellationToken cancellationToken = default,
        Action<GatewaySnapshot>? beforeEvents = null, int pageLimit = 0)
    {
        ArgumentNullException.ThrowIfNull(selected);
        var connection = Connection;
        if (!_picks.TryGetValue(selected, out var pick) || pick.Connection != connection.MountIdentity)
            throw StaleSelection();
        int limit = RequestedPage(connection, pageLimit);
        return MountAsync("session.resume", new
        {
            session_id = selected.Id, source = "desktop", selection_token = pick.Token,
            omit_messages = limit > 0 ? true : (bool?)null
        }, cancellationToken, pageLimit: limit, beforeEvents: beforeEvents, requestedId: selected.Id,
            requiredConnection: connection, verify: result =>
            {
                if (result.String("session_id") != selected.Id ||
                    !string.IsNullOrWhiteSpace(pick.Title) && result.Get("info").String("title") != pick.Title)
                    throw StaleSelection();
                return false;
            });
    }

    public Task<GatewaySnapshot> ResumeLatestAsync(string family = "cli", string? workspace = null,
        CancellationToken cancellationToken = default, Action<GatewaySnapshot>? beforeEvents = null, int pageLimit = 0)
    {
        if (family is not ("cli" or "tui")) throw new ArgumentOutOfRangeException(nameof(family));
        if (workspace != null && (workspace.Length > 4096 || string.IsNullOrWhiteSpace(workspace) || !DisplaySafe(workspace)))
            throw new ArgumentException("Invalid gateway workspace.", nameof(workspace));
        var connection = Connection;
        int limit = RequestedPage(connection, pageLimit);
        return MountAsync("session.resume", new
        {
            latest = family, workspace, source = "desktop", omit_messages = limit > 0 ? true : (bool?)null
        }, cancellationToken, pageLimit: limit, beforeEvents: beforeEvents, requiredConnection: connection,
            verify: result =>
            {
                if (result.Get("info").String("source") is { } source &&
                    (family == "cli" ? source is not ("cli" or "oneshot" or "local") : source is not ("tui" or "local")))
                    throw StaleSelection();
                return false;
            });
    }

    /// <summary>Open an existing named chat or ask the owner to resolve or create one. Main cannot prove a fresh creation.</summary>
    public Task<GatewaySnapshot> OpenNamedAsync(string title, bool createIfMissing = false,
        CancellationToken cancellationToken = default, Action<GatewaySnapshot>? beforeEvents = null,
        int pageLimit = 0, string source = "gui") =>
        NamedSessionAsync(title, createIfMissing, false, cancellationToken, beforeEvents, pageLimit, source);

    /// <summary>Never adopts an existing chat. Requires explicit exclusive-create support.</summary>
    public Task<GatewaySnapshot> CreateNamedAsync(string title, CancellationToken cancellationToken = default,
        Action<GatewaySnapshot>? beforeEvents = null, string source = "gui") =>
        NamedSessionAsync(title, true, true, cancellationToken, beforeEvents, 0, source);

    Task<GatewaySnapshot> NamedSessionAsync(string title, bool create, bool exclusive, CancellationToken token,
        Action<GatewaySnapshot>? beforeEvents, int pageLimit, string source)
    {
        title = SessionTitles.Validate(title);
        var connection = Connection;
        if (exclusive && !connection.NativeSelection)
            throw new NotSupportedException("This owner can reopen a matching chat and cannot guarantee a new named conversation.");
        int limit = RequestedPage(connection, pageLimit);
        object parameters = create
            ? new { title, source = CreationSource(source), request_id = Guid.NewGuid().ToString("N"),
                client = _sessionIdentity ? Identity : null, create_only = exclusive ? true : (bool?)null }
            : new { title, source = "desktop", omit_messages = limit > 0 ? true : (bool?)null };
        return MountAsync(create ? "session.create" : "session.resume", parameters, token,
            pageLimit: limit, beforeEvents: beforeEvents, requiredConnection: connection, verify: result =>
            {
                var actual = result.Get("info").String("title");
                if (!MatchesName(actual, title) && result.String("session_id") != title) throw StaleSelection();
                if (!create) return false;
                if (!connection.NativeSelection) return null;
                if (result.Get("named_created").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw InvalidSelection();
                var created = result.Flag("named_created");
                if (exclusive && !created || created && (actual != title || result.Get("running").ValueKind != JsonValueKind.False ||
                    result.Number("revision") != 0 || result.Number("execution_generation") != 0 ||
                    result.Flag("messages_omitted") || result.Long("message_count") is > 0 ||
                    result.Get("pending").ValueKind != JsonValueKind.Array || result.Items("pending").Any() ||
                    result.Get("messages").ValueKind != JsonValueKind.Array || result.Items("messages").Any()))
                    throw InvalidSelection();
                return created;
            });
    }
}
