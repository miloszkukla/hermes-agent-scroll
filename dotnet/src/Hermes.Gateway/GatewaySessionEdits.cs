using System.Text.Json;
using Hermes.Core;

namespace Hermes.Gateway;

/// <summary>A local review of one mounted session. It cannot be reused on another connection.</summary>
public abstract class GatewaySessionEdit
{
    internal GatewaySessionEdit(string sessionId, long revision, long generation, object connection, object mount) =>
        (SessionId, Revision, ExecutionGeneration, Connection, Mount) = (sessionId, revision, generation, connection, mount);

    public string SessionId { get; }
    public long Revision { get; }
    public long ExecutionGeneration { get; }
    internal object Connection { get; }
    internal object Mount { get; }
}

public sealed class GatewayBranch : GatewaySessionEdit
{
    internal GatewayBranch(string sessionId, long revision, long generation, object connection, object mount, long? through)
        : base(sessionId, revision, generation, connection, mount) => ThroughMessageId = through;

    public long? ThroughMessageId { get; }
}

public sealed class GatewayRename : GatewaySessionEdit
{
    internal GatewayRename(string sessionId, long revision, long generation, object connection, object mount)
        : base(sessionId, revision, generation, connection, mount) { }
}

public sealed partial class GatewayClient
{
    bool _selecting;

    void CheckSessionEdit(GatewayConnection connection, SessionState state, GatewaySessionEdit? reviewed)
    {
        CheckRewindOwner(connection, state, state.Owner);
        if (_rewinds.ContainsKey(state.Id) || state.RewindBaseline != null) throw UnresolvedEdit();
        if (state.ConnectionIdentity != connection.MountIdentity ||
            reviewed != null && (Volatile.Read(ref _selecting) || reviewed.Connection != connection.MountIdentity ||
                reviewed.Mount != Volatile.Read(ref state.RewindMount) || Volatile.Read(ref state.ChangingMount) ||
                reviewed.SessionId != state.Id || reviewed.Revision != state.Revision ||
                reviewed.ExecutionGeneration != state.Generation ||
                reviewed.ExecutionGeneration < Volatile.Read(ref state.IncomingGeneration)))
            throw StaleSelection();
    }

    GatewaySessionEdit PrepareEdit(string sessionId, string operation, long? through)
    {
        var connection = Connection;
        var state = Session(sessionId);
        lock (state)
        {
            if (_edits.TryGetValue(sessionId, out var edit) &&
                (edit.Operation != operation || Volatile.Read(ref edit.InFlight) != 0))
                throw UnresolvedEdit();
            GatewaySessionEdit reviewed = operation == "branch"
                ? new GatewayBranch(state.Id, state.Revision, state.Generation, state.ConnectionIdentity, state.RewindMount, through)
                : new GatewayRename(state.Id, state.Revision, state.Generation, state.ConnectionIdentity, state.RewindMount);
            CheckSessionEdit(connection, state, reviewed);
            return reviewed;
        }
    }

    public GatewayBranch PrepareBranch(string sessionId, long? throughMessageId = null)
    {
        if (throughMessageId is <= 0) throw new ArgumentOutOfRangeException(nameof(throughMessageId));
        return (GatewayBranch)PrepareEdit(sessionId, "branch", throughMessageId);
    }

    public GatewayRename PrepareRename(string sessionId) => (GatewayRename)PrepareEdit(sessionId, "rename", null);

    public Task<string> BranchAsync(GatewayBranch reviewed, string? title = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        return BranchCoreAsync(reviewed.SessionId, title, reviewed.ThroughMessageId, reviewed, cancellationToken);
    }

    public Task<JsonElement> RenameAsync(GatewayRename reviewed, string title, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        return MutateCoreAsync(reviewed.SessionId, "rename", new { title = SessionTitles.Validate(title) }, null, reviewed,
            cancellationToken);
    }
}
