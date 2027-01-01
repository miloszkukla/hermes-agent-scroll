using Hermes.Context;

namespace Hermes.Routines;

/// <summary>A host capability tied to one running attempt. No delivery credentials or model input are accepted here.</summary>
public sealed class RoutineExecution
{
    private readonly RoutineStore _store;
    public string RunId { get; }

    internal RoutineExecution(RoutineStore store, string runId)
    {
        _store = store;
        RunId = runId;
    }

    /// <summary>Bind the new native chat once, immediately after creation and before sending the prompt.</summary>
    public void LinkSession(string sessionId)
    {
        if (!ValidSession(sessionId))
            throw new ArgumentException("Link a newly created native chat ID.", nameof(sessionId));
        if (!_store.Write(db => db.LinkSession(RunId, sessionId)))
            throw new InvalidOperationException("The routine is no longer running or a chat is already linked.");
    }

    internal static bool ValidSession(string? id) => id is { Length: 32 } && Guid.TryParseExact(id, "N", out var guid)
        && guid != Guid.Empty && guid.ToString("N") == id;
}

internal static class RoutineInbox
{
    internal static string Label(string? name) => SecretRedactor.Redact(name ?? "");

    internal static bool Visible(RoutineRunStatus status, string? output) => status switch
    {
        RoutineRunStatus.Succeeded => !string.IsNullOrWhiteSpace(output) && !ReportFilter.Silent(output),
        RoutineRunStatus.Failed or RoutineRunStatus.Interrupted or RoutineRunStatus.Cancelled => true,
        _ => false
    };
}

public sealed partial class RoutineScheduler
{
    /// <summary>Newest finished results first. Output and errors are previews of up to 640 characters.</summary>
    public IReadOnlyList<RoutineRun> Inbox(bool unreadOnly = false, string? routineId = null, RoutineRunStatus? status = null,
        int limit = 100, int offset = 0, string? query = null)
    {
        if (routineId != null)
            ArgumentException.ThrowIfNullOrWhiteSpace(routineId);
        if (status.HasValue && !Enum.IsDefined(status.Value))
            throw new ArgumentOutOfRangeException(nameof(status));
        if (limit is < 1 or > 200)
            throw new ArgumentOutOfRangeException(nameof(limit), "Show between 1 and 200 results at a time.");
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (query?.Length > 256)
            throw new ArgumentException("Use a search term of at most 256 characters.", nameof(query));
        string? term = string.IsNullOrWhiteSpace(query) ? null : query.Trim();
        return _store.Read(db => db.Inbox(unreadOnly, routineId, status, limit, offset, term));
    }

    /// <summary>Return the complete result without changing its read state. A removed result has no link.</summary>
    public RoutineRun? GetInboxItem(string runId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        return _store.Read(db => db.GetInboxItem(runId));
    }

    public int UnreadCount() => _store.Read(db => db.UnreadCount());

    /// <summary>Set or clear the read flag. Returns false for a missing or hidden result.</summary>
    public bool MarkRead(string runId, bool read = true, string? expectedSessionId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        if (expectedSessionId != null && !RoutineExecution.ValidSession(expectedSessionId)) return false;
        return _store.Write(db => db.MarkRead(runId, read, expectedSessionId));
    }

    public int MarkAllRead(string? routineId = null)
    {
        if (routineId != null)
            ArgumentException.ThrowIfNullOrWhiteSpace(routineId);
        return _store.Write(db => db.MarkAllRead(routineId));
    }
}
