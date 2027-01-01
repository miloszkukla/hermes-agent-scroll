using Microsoft.Data.Sqlite;

namespace Hermes.Board;

public sealed record BoardTask(
    string Id, string Title, string? Body, string? Assignee, string Status, int Priority,
    string? Tenant, string? Result, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt, string? BlockKind, int BlockRecurrences);

public sealed record BoardComment(long Id, string TaskId, string Author, string Body, DateTimeOffset CreatedAt);

public sealed record BoardEvent(
    long Id, string TaskId, string Kind, string? FromStatus, string? ToStatus, string? Detail, DateTimeOffset CreatedAt);

public sealed record BoardDetails(
    BoardTask Task, IReadOnlyList<BoardTask> Parents, IReadOnlyList<BoardTask> Children,
    IReadOnlyList<BoardComment> Comments, IReadOnlyList<BoardEvent> Events);

internal sealed record BoardRow(BoardTask Task, IReadOnlyList<string> Parents, IReadOnlyList<string> Children);

/// <summary>One local board per profile. No connection or transaction stays open while a human reviews a tool request.</summary>
public sealed partial class BoardStore
{
    private readonly BoardDatabase _database;
    private readonly long? _expectedVersion;

    public static IReadOnlyList<string> Statuses { get; } =
        Array.AsReadOnly<string>(["triage", "todo", "ready", "running", "blocked", "review", "done", "archived"]);

    public string DatabasePath => _database.Path;

    public BoardStore(string profileHome) => _database = new BoardDatabase(profileHome);

    private BoardStore(BoardDatabase database, long expectedVersion)
    {
        _database = database;
        _expectedVersion = expectedVersion;
    }

    internal BoardStore Snapshot() =>
        new(_database, File.Exists(DatabasePath) ? _database.Run(false, db => db.Version) : 0);

    private T Write<T>(Func<BoardTransaction, T> operation) => _database.Run(true, operation, _expectedVersion);

    private static string Required(string? value, string field, int maximum)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, field);
        value = value.Trim();
        if (value.Length > maximum || value.Any(c => c is '\0' or >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069'))
            throw new ArgumentException($"{field} contains hidden controls or exceeds {maximum} characters.");
        return value;
    }

    private static string? Optional(string? value, string field, int maximum) =>
        string.IsNullOrWhiteSpace(value) ? null : Required(value, field, maximum);

    private static string Status(string value) =>
        Statuses.Contains(value) ? value : throw new ArgumentException("Unknown board status.");

    private static string? Text(SqliteDataReader row, string name) => row[name] as string;

    private static DateTimeOffset Stamp(long time) => DateTimeOffset.FromUnixTimeMilliseconds(time);

    private static BoardTask Card(SqliteDataReader row) => new(
        (string)row["id"], (string)row["title"], Text(row, "body"), Text(row, "assignee"), (string)row["status"],
        row.GetInt32(row.GetOrdinal("priority")), Text(row, "tenant"), Text(row, "result"),
        Stamp((long)row["created_at"]), Stamp((long)row["updated_at"]),
        row["started_at"] is long start ? Stamp(start) : null, row["completed_at"] is long end ? Stamp(end) : null,
        Text(row, "block_kind"), row.GetInt32(row.GetOrdinal("block_recurrences")));

    private static BoardTask Find(BoardTransaction db, string id) =>
        db.Query("SELECT * FROM tasks WHERE id=$p0;", Card, Required(id, "task_id", 128)).SingleOrDefault()
            ?? throw new KeyNotFoundException("No matching task on this board.");

    public BoardTask Get(string id) => _database.Run(false, db => Find(db, id));

    public IReadOnlyList<BoardTask> List(string? status = null, string? assignee = null, string? tenant = null,
        bool includeArchived = false, int limit = 50, int offset = 0)
    {
        if (status != null) Status(status);
        if (limit is < 1 or > 200 || offset < 0)
            throw new ArgumentOutOfRangeException(nameof(limit), "Use a limit of 1–200 and a nonnegative offset.");
        return _database.Run(false, db => Select(db, status, assignee, tenant, includeArchived, limit, offset));
    }

    private static List<BoardTask> Select(BoardTransaction db, string? status, string? assignee, string? tenant,
        bool includeArchived, int limit, int offset) =>
        db.Query("""
            SELECT * FROM tasks
            WHERE ($p0 IS NULL OR status=$p0)
              AND ($p1 IS NULL OR assignee=$p1)
              AND ($p2 IS NULL OR tenant=$p2)
              AND ($p3 OR status <> 'archived')
            ORDER BY priority DESC, created_at, rowid
            LIMIT $p4 OFFSET $p5;
            """, Card, status, Optional(assignee, "assignee", 128), Optional(tenant, "tenant", 128),
            includeArchived || status == "archived", limit, offset);

    internal List<BoardRow> Page(string? status, string? assignee, string? tenant, bool includeArchived, int limit, int offset) =>
        _database.Run(false, db =>
        {
            var cards = Select(db, status, assignee, tenant, includeArchived, limit + 1, offset);
            return cards.Select(card => new BoardRow(card,
                db.Query("SELECT parent_id FROM task_links WHERE child_id=$p0 ORDER BY parent_id;", r => r.GetString(0), card.Id),
                db.Query("SELECT child_id FROM task_links WHERE parent_id=$p0 ORDER BY child_id;", r => r.GetString(0), card.Id))).ToList();
        });

    private static List<BoardTask> Related(BoardTransaction db, string id, bool parents) =>
        db.Query(parents
            ? "SELECT t.* FROM tasks t JOIN task_links l ON t.id=l.parent_id WHERE l.child_id=$p0 ORDER BY l.rowid;"
            : "SELECT t.* FROM tasks t JOIN task_links l ON t.id=l.child_id WHERE l.parent_id=$p0 ORDER BY l.rowid;", Card, id);

    public BoardDetails Details(string id) => _database.Run(false, db =>
    {
        var task = Find(db, id);
        var comments = db.Query("SELECT * FROM task_comments WHERE task_id=$p0 ORDER BY id;",
            r => new BoardComment((long)r["id"], task.Id, (string)r["author"], (string)r["body"], Stamp((long)r["created_at"])), task.Id);
        var events = db.Query("SELECT * FROM task_events WHERE task_id=$p0 ORDER BY id;",
            r => new BoardEvent((long)r["id"], task.Id, (string)r["kind"], Text(r, "from_status"),
                Text(r, "to_status"), Text(r, "detail"), Stamp((long)r["created_at"])), task.Id);
        return new BoardDetails(task, Related(db, task.Id, true), Related(db, task.Id, false), comments, events);
    });

    public BoardTask Create(string title, string? body = null, string? assignee = null, int priority = 0,
        IReadOnlyList<string>? parents = null, string? tenant = null, bool triage = false, string? idempotencyKey = null)
    {
        title = Required(title, "title", 512);
        body = Optional(body, "body", 32_000);
        assignee = Optional(assignee, "assignee", 128);
        tenant = Optional(tenant, "tenant", 128);
        idempotencyKey = Optional(idempotencyKey, "idempotency_key", 256);
        if (parents?.Count > 128)
            throw new ArgumentException("A task can start with at most 128 parents.");
        return Write(db =>
        {
            if (idempotencyKey != null && db.Query("""
                SELECT * FROM tasks WHERE idempotency_key=$p0 AND status <> 'archived';
                """, Card, idempotencyKey).SingleOrDefault() is { } existing)
                return existing;

            var dependencies = (parents ?? []).Select(parent => Find(db, parent)).DistinctBy(t => t.Id).ToArray();
            tenant ??= dependencies.Select(t => t.Tenant).FirstOrDefault(t => t != null);
            var pending = dependencies.FirstOrDefault(t => !Terminal(t.Status));
            var status = triage ? "triage" : pending == null ? "ready" : "todo";
            var id = "t_" + Guid.NewGuid().ToString("N")[..16];
            db.Execute("""
                INSERT INTO tasks(id, title, body, assignee, status, priority, tenant, idempotency_key, created_at, updated_at)
                VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8,$p8);
                """, id, title, body, assignee, status, priority, tenant, idempotencyKey, db.Now);
            foreach (var parent in dependencies)
                db.Execute("INSERT INTO task_links(parent_id, child_id) VALUES($p0,$p1);", parent.Id, id);
            db.Event(id, "created", null, status, assignee);
            if (status == "todo")
                db.Event(id, "dependency_wait", null, status, pending!.Id);
            return Find(db, id);
        });
    }

    public BoardTask Assign(string id, string? assignee) => Write(db =>
    {
        var task = Find(db, id);
        assignee = Optional(assignee, "assignee", 128);
        if (task.Assignee == assignee) return task;
        if (task.Status == "running")
            throw new InvalidOperationException("Requeue the running task before reassigning it.");
        db.Execute("UPDATE tasks SET assignee=$p1 WHERE id=$p0;", task.Id, assignee);
        db.Event(task.Id, "assigned", task.Status, task.Status, assignee);
        return Find(db, task.Id);
    });

    public BoardTask Update(string id, string? title = null, string? body = null, int? priority = null) => Write(db =>
    {
        var task = Find(db, id);
        var updated = task with
        {
            Title = title == null ? task.Title : Required(title, "title", 512),
            Body = body == null ? task.Body : Optional(body, "body", 32_000),
            Priority = priority ?? task.Priority
        };
        if (task == updated) return task;
        db.Execute("UPDATE tasks SET title=$p1, body=$p2, priority=$p3 WHERE id=$p0;",
            task.Id, updated.Title, updated.Body, updated.Priority);
        db.Event(task.Id, "updated", task.Status, task.Status);
        return Find(db, task.Id);
    });

    public BoardComment Comment(string id, string body, string author = "user") => Write(db =>
    {
        var task = Find(db, id);
        author = Required(author, "author", 128);
        body = Required(body, "body", 16_000);
        var key = db.Scalar("""
            INSERT INTO task_comments(task_id, author, body, created_at)
            VALUES($p0,$p1,$p2,$p3) RETURNING id;
            """, task.Id, author, body, db.Now);
        db.Event(task.Id, "commented", task.Status, task.Status, author);
        return new BoardComment(key, task.Id, author, body, Stamp(db.Now));
    });
}
