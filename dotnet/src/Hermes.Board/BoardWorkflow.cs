using Hermes.Context;

namespace Hermes.Board;

public sealed partial class BoardStore
{
    private static bool Terminal(string status) => status is "done" or "archived";

    private static bool Pending(BoardTransaction db, string id) => db.Scalar("""
        SELECT EXISTS(
            SELECT 1 FROM task_links l JOIN tasks t ON l.parent_id=t.id
            WHERE l.child_id=$p0 AND t.status NOT IN ('done','archived')
        );
        """, id) != 0;

    private static BoardTask Recompute(BoardTransaction db, BoardTask task, string changedParent)
    {
        if (task.Status is not ("todo" or "ready")) return task;
        var next = Pending(db, task.Id) ? "todo" : "ready";
        if (next == task.Status) return task;
        db.Execute("UPDATE tasks SET status=$p1 WHERE id=$p0;", task.Id, next);
        db.Event(task.Id, next == "ready" ? "promoted" : "dependency_wait", task.Status, next, changedParent);
        return Find(db, task.Id);
    }

    public BoardTask Link(string parentId, string childId) => Write(db =>
    {
        var parent = Find(db, parentId);
        var child = Find(db, childId);
        if (parent.Id == child.Id)
            throw new ArgumentException("A task cannot depend on itself.");
        if (child.Status == "running")
            throw new InvalidOperationException("The child is already running. Requeue it before adding dependencies.");

        // UNION also terminates if a database was edited outside this application.
        if (db.Scalar("""
            WITH RECURSIVE descendants(id) AS (
                SELECT child_id FROM task_links WHERE parent_id=$p0
                UNION
                SELECT l.child_id FROM task_links l JOIN descendants d ON l.parent_id=d.id
            )
            SELECT EXISTS(SELECT 1 FROM descendants WHERE id=$p1);
            """, child.Id, parent.Id) != 0)
            throw new ArgumentException("That dependency would create a cycle.");
        if (db.Execute("INSERT OR IGNORE INTO task_links(parent_id, child_id) VALUES($p0,$p1);", parent.Id, child.Id) == 0)
            return child;
        db.Event(child.Id, "linked", child.Status, child.Status, parent.Id);
        return Recompute(db, Find(db, child.Id), parent.Id);
    });

    public BoardTask Unlink(string parentId, string childId) => Write(db =>
    {
        var parent = Find(db, parentId);
        var child = Find(db, childId);
        if (db.Execute("DELETE FROM task_links WHERE parent_id=$p0 AND child_id=$p1;", parent.Id, child.Id) == 0)
            return child;
        db.Event(child.Id, "unlinked", child.Status, child.Status, parent.Id);
        return Recompute(db, Find(db, child.Id), parent.Id);
    });

    public BoardTask Transition(string id, string status, string? reason = null) =>
        Write(db => Move(db, Find(db, id), Status(status), reason));

    public BoardTask Block(string id, string reason, string? kind = null) => Write(db =>
        Move(db, Find(db, id), "blocked", Required(reason, "reason", 16_000), blockKind: kind));

    public BoardTask Unblock(string id) => Write(db =>
    {
        var task = Find(db, id);
        if (task.Status != "blocked")
            throw new InvalidOperationException("Only a blocked task can be unblocked.");
        return Move(db, task, "ready", null);
    });

    public BoardTask RequestReview(string id, string summary, string? reviewer = null) => Write(db =>
        Move(db, Find(db, id), "review", Required(summary, "summary", 16_000), reviewer: Optional(reviewer, "reviewer", 128)));

    public BoardTask RequestChanges(string id, string reason) => Write(db =>
    {
        var task = Find(db, id);
        if (task.Status != "review")
            throw new InvalidOperationException("Only a task in review can be returned for changes.");
        return Move(db, task, "ready", Required(reason, "reason", 16_000));
    });

    private static BoardTask Move(BoardTransaction db, BoardTask task, string status, string? reason,
        string? reviewer = null, string? blockKind = null)
    {
        if (task.Status == status) return task;
        if (Terminal(task.Status) && status is not ("archived" or "ready" or "todo" or "triage"))
            throw new InvalidOperationException("Reopen the completed or archived task before continuing work.");
        if (task.Status == "archived" && db.Scalar("""
            SELECT EXISTS(SELECT 1 FROM tasks a JOIN tasks b ON a.idempotency_key=b.idempotency_key
                WHERE a.id=$p0 AND b.status <> 'archived');
            """, task.Id) != 0)
            throw new InvalidOperationException("Another active task already uses this idempotency key.");
        if (Optional(reason, "reason", 16_000) is { } note)
            reason = SecretRedactor.Redact(note);
        else
            reason = null;

        var pending = Pending(db, task.Id);
        if (pending && status is "running" or "review" or "done")
            throw new InvalidOperationException("Complete the open parents before advancing this task.");
        var state = db.Query("SELECT resume_status, implementer FROM tasks WHERE id=$p0;",
            row => (Resume: Text(row, "resume_status"), Implementer: Text(row, "implementer")), task.Id).Single();
        var next = status;
        var kind = status;
        var assignee = task.Assignee;
        var implementer = state.Implementer;
        var block = task.BlockKind;
        var recurrences = task.BlockRecurrences;
        var result = task.Result;
        string? resume = null;
        switch (status)
        {
            case "todo":
            case "ready":
                next = pending ? "todo" : "ready";
                kind = "requeued";
                if (task.Status == "blocked")
                {
                    if (!pending && state.Resume == "review") next = "review";
                    kind = "unblocked";
                }
                else if (task.Status == "review")
                {
                    assignee = implementer;
                    implementer = null;
                    kind = "changes_requested";
                }
                else if (Terminal(task.Status))
                    kind = "reopened";
                result = null;
                break;
            case "running":
                if (task.Status != "ready")
                    throw new InvalidOperationException("Only a ready task can start running.");
                kind = "started";
                result = null;
                break;
            case "blocked":
                if (blockKind is not (null or "needs_input" or "capability" or "transient" or "dependency"))
                    throw new ArgumentException("Unknown block kind.");
                if (blockKind == "dependency" && pending)
                {
                    next = "todo";
                    kind = "dependency_wait";
                    block = blockKind;
                }
                else
                {
                    if (blockKind == "dependency") blockKind = "needs_input";
                    recurrences = blockKind == block ? recurrences + 1 : 1;
                    block = blockKind;
                    if (recurrences >= 2)
                    {
                        next = "triage";
                        kind = "block_loop_detected";
                    }
                    else resume = task.Status;
                }
                result = reason;
                break;
            case "review":
                if (task.Status is not ("ready" or "running"))
                    throw new InvalidOperationException("Request review from ready or running work.");
                implementer = assignee;
                assignee = reviewer ?? assignee;
                kind = "review_requested";
                result = reason;
                break;
            case "done":
                if (task.Status is "blocked" or "triage")
                    throw new InvalidOperationException("Return the task to the queue before marking it done.");
                block = null;
                recurrences = 0;
                kind = "completed";
                result = reason ?? task.Result;
                break;
            case "triage":
                result = reason;
                break;
        }

        if (next == task.Status) return task;
        var terminalChange = Terminal(task.Status) != Terminal(next);
        var children = terminalChange ? Related(db, task.Id, false) : [];
        if (terminalChange && !Terminal(next) && children.Any(t => t.Status == "running"))
            throw new InvalidOperationException("A dependent task is already running. Requeue it before reopening this task.");

        db.Execute("""
            UPDATE tasks SET status=$p1, result=$p2, assignee=$p3,
                started_at=CASE WHEN $p1='running' THEN $p4 ELSE started_at END,
                completed_at=CASE WHEN $p1='done' THEN $p4 WHEN $p1='archived' THEN completed_at END,
                block_kind=$p5, block_recurrences=$p6, resume_status=$p7, implementer=$p8
            WHERE id=$p0;
            """, task.Id, next, result, assignee, db.Now, block, recurrences, resume, implementer);
        db.Event(task.Id, kind, task.Status, next, reason);
        foreach (var child in children)
            Recompute(db, child, task.Id);
        return Find(db, task.Id);
    }
}
