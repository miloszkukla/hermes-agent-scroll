using Hermes.Application;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private SessionInfo Resolve(string selector, bool archived = false)
    {
        if (_host.Store.Get(selector) is { } exact)
            return exact;
        var matches = new List<SessionInfo>();
        SessionInfo? latest = null;
        for (int offset = 0; ; offset += 200)
        {
            var page = _host.Store.List(archived, 200, offset);
            foreach (var item in page)
            {
                if (latest == null || item.UpdatedAt > latest.UpdatedAt)
                    latest = item;
                if (item.Id.StartsWith(selector, StringComparison.OrdinalIgnoreCase) ||
                    item.Title.Equals(selector, StringComparison.OrdinalIgnoreCase))
                    matches.Add(item);
            }
            if (page.Count < 200)
                break;
        }
        if (selector == "latest" && latest != null)
            return latest;
        return matches.Count switch
        {
            0 => throw new KeyNotFoundException("No matching session in this profile."),
            1 => matches[0],
            _ => throw new ArgumentException("Multiple sessions match. Use a longer ID.")
        };
    }

    private static object Overview(SessionInfo row) => new
    {
        row.Id, row.Title, row.Workspace, row.Model, row.CreatedAt, row.UpdatedAt,
        row.Pinned, row.Archived, row.ParentId, row.MessageCount, row.InputTokens, row.OutputTokens, row.ApiManaged
    };

    private static string Label(SessionInfo row) =>
        $"{(row.Pinned ? "*" : " ")} {row.Id}  {row.UpdatedAt.LocalDateTime:yyyy-MM-dd HH:mm}  {(row.ApiManaged ? "[API] " : "")}{row.Title}";

    private static SessionInfo RequirePrivate(SessionInfo session) => session.ApiManaged
        ? throw new InvalidOperationException($"This chat is shared with API clients. Run 'sessions branch {session.Id}' to continue privately.")
        : session;

    private int ShowSessions(IEnumerable<SessionInfo> sessions)
    {
        var rows = sessions.ToArray();
        return Print(rows.Select(Overview), string.Join('\n', rows.Select(Label)));
    }

    private int Search(string query)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var hits = _host.Store.Search(query, _args.Has("archived"), _args.Number("limit") ?? 50);
        return Print(hits.Select(h => new { session = Overview(h.Session), h.Sequence, h.Snippet }),
            string.Join('\n', hits.Select(h => $"{Label(h.Session)}\n  {h.Snippet}")));
    }

    private int History(SessionInfo session)
    {
        var rows = _host.Store.Messages(session.Id).Where(m => m.Role is "user" or "assistant" or "tool").ToArray();
        var messages = rows.Select(m => new
        {
            m.Role, m.Content, m.ToolName, m.IsError, m.Sequence, m.Timestamp,
            calls = m.ToolCalls?.Select(t => t.Name), attachments = m.Attachments?.Select(a => a.Name)
        });
        return Print(new { session = Overview(session), messages }, string.Join('\n', rows.Select(Display)));
    }

    private string Display(ChatMessage message)
    {
        string tools = message.ToolCalls is { Count: > 0 } calls ? " [" + string.Join(", ", calls.Select(t => t.Name)) + "]" : "";
        string files = message.Attachments is { Count: > 0 } items ? " [" + string.Join(", ", items.Select(a => a.Name)) + "]" : "";
        string time = TimeLabels && message.Role is "user" or "assistant" ? DisplayPreferences.MessageTime(message.Timestamp) : "";
        return $"{message.Role}{(time.Length == 0 ? "" : " " + time)}{tools}{files} › {message.Content}";
    }

    private async Task<int> CompactAsync(string id, string? focus, CancellationToken token)
    {
        var request = Hermes.Context.CompressionRequest.Parse(focus);
        var result = await _host.CompressAsync(id, request.Focus, token, previewOnly: request.Preview, keepLast: request.KeepLast);
        string label = request.Preview ? "Local preview only. Approximate tokens" : "Approximate tokens";
        string keep = request.KeepLast is int count ? $"  Protected exchanges  {count}" : "";
        return Print(new { request.Preview, request.KeepLast, result.Changed, result.TokensBefore, result.TokensAfter,
                result.Fits, result.UsedFallback },
            $"{label} {result.TokensBefore} → {result.TokensAfter}" + (result.Changed ? "" : " (unchanged)") + keep);
    }

    private async Task<int> SessionsAsync(CancellationToken token)
    {
        bool named = _args.Command is "sessions" or "session";
        string action = named ? _args.Action : _args.Command;
        int offset = named ? 2 : 1;
        switch (action)
        {
            case "" or "list":
                return ShowSessions(_host.Store.List(_args.Has("archived"), _args.Number("limit") ?? 50));
            case "new" or "create":
                if (_args.Has("name") && _args.At(offset) != null)
                    throw new ArgumentException("Supply only one session name.");
                var created = _host.Sessions.New(_args.At(offset) == null ? _args.Get("name") : _args.Join(offset), ChatWorkspace());
                return Print(Overview(created), created.Id);
            case "search":
                return Search(_args.Join(offset));
            case "recall":
                return Recall(_args.Join(offset), token);
            case "recover-legacy":
                return await RecoverLegacyAsync(offset, token);
            case "import" or "import-hermes":
                string path = _args.Require(offset, "Supply the session file path.");
                bool restore = _args.Has("restore-workspace");
                var imported = action == "import-hermes"
                    ? _host.Store.ImportHermes(path, _args.At(offset + 1), restore)
                    : _host.Store.ImportManyJson(await ReadTextAsync(path, token), restore);
                return ShowSessions(imported);
        }

        if (action is "compact" or "compress" && (_args.Resume != null || _args.Has("session-id")) && _args.At(offset) != null)
            throw new ArgumentException("Supply only one session ID. Use sessions compress ID with a positional focus.");
        string selector = _args.At(offset) ?? _args.Resume ?? (action is "compact" or "compress" ? _args.Get("session-id") : null) ??
            (action == "history" ? "latest" : throw new ArgumentException("Specify the session ID."));
        var session = Resolve(selector, _args.Has("archived") || action == "restore");
        switch (action)
        {
            case "show" or "history":
                return History(session);
            case "plan":
                return ShowPlan(RequirePrivate(session).Id);
            case "agents" or "tasks":
                if (_args.Get("format") is not (null or "text" or "json"))
                    throw new ArgumentException("Use text or JSON for worker reports.");
                return NativeWorkerRead(RequirePrivate(session).Id, WorkerCommand.Parse(_args.Join(offset + 1)));
            case "goal":
                return SessionGoalCommand(RequirePrivate(session).Id, _args.Join(offset + 1));
            case "loop":
                return SessionLoopCommand(RequirePrivate(session).Id, _args.Join(offset + 1));
            case "model":
                RequirePrivate(session);
                var target = _host.ReviewProvider(session.Id);
                if (_args.Get("model") is not { Length: > 0 } selected)
                    return Print(new { session.Id, session.Model, target.PreviousOrigin, target.Endpoint, target.Protocol,
                        target.KeyVariable, target.NeedsConfirmation },
                        $"Model  {session.Model}\nPrevious provider  {target.PreviousOrigin ?? "Unknown"}\n" +
                        $"Profile destination  {target.Endpoint}  ·  {target.Protocol}\n" +
                        (target.NeedsConfirmation ? "Review required. Select a model with --model ID." : "Provider matches."));
                if (target.NeedsConfirmation && !await ConfirmAsync(ProviderWarning(target, selected), token))
                    return 1;
                _host.ChooseChatModel(target, selected, confirmProvider: target.NeedsConfirmation);
                break;
            case "rename":
                _args.Require(offset + 1, "Supply a new title.");
                session = _host.Sessions.Rename(_host.Sessions.Capture(RequirePrivate(session).Id), _args.Join(offset + 1));
                break;
            case "pin" or "unpin":
                _host.Store.Pin(session.Id, action == "pin");
                break;
            case "archive" or "restore":
                if (LocalTerminal) _host.ArchiveInteractiveChat(session.Id, action == "archive");
                else _host.ArchiveChat(session.Id, action == "archive");
                break;
            case "branch" or "fork":
                if (_args.Has("name") && _args.At(offset + 1) != null)
                    throw new ArgumentException("Supply only one branch name.");
                string? title = _args.Get("name") ?? SessionSelector.BranchTitle(_args.Join(offset + 1));
                session = _host.Sessions.Branch(session.Id, _args.Number("through"), title);
                break;
            case "delete":
                if (!await ConfirmAsync($"Delete session {session.Id} permanently?", token))
                    return 1;
                _host.DeleteChat(session.Id);
                return Print(new { deleted = session.Id }, "Deleted " + session.Id);
            case "compact" or "compress":
                if (_args.Has("apply") || _args.Get("format") is not (null or "text" or "json"))
                    throw new ArgumentException("Use sessions compress ID [--preview] [--json].");
                string arguments = _args.Join(offset + 1);
                if (_args.Number("keep") is int keep)
                {
                    if (arguments.Length > 0) throw new ArgumentException("Choose a focus or --keep N.");
                    arguments = $"--keep {keep}";
                }
                if (_args.Has("preview") || _args.Has("dry-run")) arguments += " --preview";
                return await CompactAsync(session.Id, arguments, token);
            case "export":
                return await ExportAsync(session.Id, _args.Get("output") ?? _args.At(offset + 1), token);
            default:
                throw new ArgumentException("Unknown sessions command.");
        }
        var updated = _host.Store.Get(session.Id)!;
        return Print(Overview(updated), Label(updated));
    }

    private static string ProviderWarning(ChatProviderChoice target, string model) =>
        $"Switch this conversation from {target.PreviousOrigin ?? "an unknown provider"} to {target.Endpoint} " +
        $"({target.Protocol}, model {model})? Future turns may share history, attachments and tool results with this provider.";

    private async Task<int> ExportAsync(string id, string? destination, CancellationToken token)
    {
        if (_args.Get("format") is "trajectory" or "sharegpt")
            return await ExportTrajectoryAsync(id, destination, token);
        bool json = _args.Get("format") switch
        {
            "json" => true,
            "md" or "markdown" => false,
            null => destination?.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ?? _args.Json,
            _ => throw new ArgumentException("Choose json, md or trajectory for a session export.")
        };
        string content = json ? _host.Store.ExportJson(id) : _host.Store.ExportMarkdown(id);
        if (destination is null or "-")
        {
            output.WriteLine(json ? content : Clean(content));
            return 0;
        }
        if (File.Exists(destination) && !await ConfirmAsync("Overwrite the existing export?", token))
            return 1;
        Profile.WriteAtomic(destination, content);
        return Print(new { id, path = Path.GetFullPath(destination) }, destination);
    }

    private async Task<string> ReadTextAsync(string path, CancellationToken token) =>
        path == "-" ? await input.ReadToEndAsync(token) : await File.ReadAllTextAsync(path, token);
}
