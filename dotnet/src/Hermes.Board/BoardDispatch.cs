namespace Hermes.Board;

/// <summary>A read-only snapshot for an operator's decision. A changed board invalidates the approval.</summary>
public sealed class BoardDispatch
{
    private readonly BoardStore _snapshot;
    public BoardDetails Details { get; }

    internal BoardDispatch(BoardStore snapshot, BoardDetails details) => (_snapshot, Details) = (snapshot, details);

    public BoardAssignment Start(string sessionId) => _snapshot.StartDispatch(Details.Task.Id, sessionId);
}

/// <summary>Only the current run may settle a task. A later assignment always wins.</summary>
public sealed class BoardAssignment
{
    internal BoardTask Task { get; }
    internal long Started { get; }
    internal string Database { get; }
    internal BoardAssignment(BoardTask task, long started, string database) => (Task, Started, Database) = (task, started, database);
}

public sealed partial class BoardStore
{
    public BoardDispatch PrepareDispatch(string id)
    {
        var snapshot = Snapshot();
        var details = snapshot.Details(id);
        if (details.Task.Status != "ready")
            throw new InvalidOperationException("Only a ready task can be run by an agent.");
        return new(snapshot, details);
    }

    internal BoardAssignment StartDispatch(string id, string sessionId) => Write(db =>
    {
        var task = Find(db, id);
        if (task.Status != "ready") throw new InvalidOperationException("This task is no longer ready.");
        var running = Move(db, task, "running", "Agent chat " + Required(sessionId, "session", 256));
        return new BoardAssignment(running, db.Version, DatabasePath);
    });

    /// <summary>Always require human review. Failure or cancellation returns the task to the ready queue.</summary>
    public bool FinishDispatch(BoardAssignment owner, string detail, bool succeeded) => Write(db =>
    {
        if (owner.Database != DatabasePath) return false;
        var current = Find(db, owner.Task.Id);
        if (current.Status != "running" || db.Scalar("""
            SELECT COALESCE(MAX(id), 0) FROM task_events WHERE task_id=$p0 AND kind='started';
            """, current.Id) != owner.Started)
            return false;
        // A comment may arrive while the model works. Do not review a new task description against the old prompt.
        var edited = current.Title != owner.Task.Title || current.Body != owner.Task.Body || current.Assignee != owner.Task.Assignee;
        Move(db, current, succeeded && !edited ? "review" : "ready",
            edited ? "Task changed during the agent run. Review the saved chat." : Required(detail, "detail", 16_000));
        return !edited;
    });
}
