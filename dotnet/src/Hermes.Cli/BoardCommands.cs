using Hermes.Board;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private static string TaskLabel(BoardTask row) => $"{row.Id}  {row.Status,-10} {row.Assignee ?? "—",-12} {row.Title}";

    private async Task<int> RunTaskAsync(CancellationToken token)
    {
        var id = _args.Require(2, "Use kanban run ID [--workspace DIR].");
        if (!CanAsk) throw new InvalidOperationException("Run the task from an interactive terminal to review the prompt.");
        var directory = _args.Get("workspace") is { } path ? Workspace(path) : null;
        var result = await _host.RunBoardTaskAsync(id, directory, ApproveAsync, token);
        if (result == null) return Print(new { cancelled = true }, "Cancelled.");
        var status = result.SentForReview ? "Ready for review" : "The task changed. Inspect the saved chat";
        return Print(result, $"{status}  ·  {result.SessionId}\n\n{result.Text}");
    }

    private int BoardCommand()
    {
        var board = _host.Board;
        string? assigned = _args.Get("assignee");
        switch (_args.Action)
        {
            case "" or "list":
                var tasks = board.List(_args.Get("status"), assigned, _args.Get("tenant"),
                    _args.Has("archived"), _args.Number("limit") ?? 50);
                return Print(tasks, string.Join('\n', tasks.Select(TaskLabel)));
            case "create" or "add":
                var item = board.Create(_args.Get("title") ?? _args.Join(2), _args.Get("body"), assigned,
                    _args.Number("priority") ?? 0, _args.All("parent"), _args.Get("tenant"), _args.Has("triage"),
                    _args.Get("idempotency-key"));
                return Print(item, TaskLabel(item));
        }

        string id = _args.Require(2, "Supply the task ID.");
        string Reason(int offset) => _args.Get("reason") ?? _args.Join(offset);
        switch (_args.Action)
        {
            case "get" or "show":
                var details = board.Details(id);
                var lines = new List<string> { TaskLabel(details.Task), details.Task.Body ?? "" };
                if (details.Task.Result != null)
                    lines.Add(details.Task.Result);
                lines.AddRange(details.Parents.Select(t => "Requires  " + TaskLabel(t)));
                lines.AddRange(details.Children.Select(t => "Enables   " + TaskLabel(t)));
                lines.AddRange(details.Comments.Select(c => $"{c.Author} › {c.Body}"));
                return Print(details, string.Join('\n', lines.Where(s => s.Length > 0)));
            case "comment":
                var comment = board.Comment(id, _args.Get("body") ?? _args.Join(3));
                return Print(comment, $"{comment.Author} › {comment.Body}");
        }

        var task = _args.Action switch
        {
            "assign" => board.Assign(id, assigned ?? _args.Require(3, "Supply an assignee.")),
            "unassign" => board.Assign(id, null),
            "edit" or "update" => board.Update(id, _args.Get("title"), _args.Get("body"), _args.Number("priority")),
            "link" => board.Link(id, _args.Require(3, "Use kanban link PARENT CHILD.")),
            "unlink" => board.Unlink(id, _args.Require(3, "Use kanban unlink PARENT CHILD.")),
            "block" => board.Block(id, Reason(3)),
            "unblock" => board.Unblock(id),
            "review" => board.RequestReview(id, Reason(3), assigned),
            "changes" => board.RequestChanges(id, Reason(3)),
            "done" => board.Transition(id, "done", Reason(3)),
            "archive" => board.Transition(id, "archived"),
            "status" or "move" => board.Transition(id, _args.Get("status") ??
                _args.Require(3, "Use kanban status ID STATUS [REASON]."), Reason(4)),
            _ => throw new ArgumentException("Unknown kanban command.")
        };
        return Print(task, TaskLabel(task));
    }
}
