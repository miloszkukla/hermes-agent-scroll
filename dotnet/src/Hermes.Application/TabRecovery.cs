using Hermes.Storage;

namespace Hermes.Application;

/// <summary>One verified private archive, valid only in the host that performed it.</summary>
public sealed class ArchiveUndo
{
    internal ArchiveUndo(ArchivedSelection state, string title) => (State, Title) = (state, title);
    internal ArchivedSelection State { get; }
    public string Id => State.Id;
    public string Title { get; }
}

public sealed partial class AgentHost
{
    public ArchiveUndo ArchiveInteractiveChat(SessionChoice choice)
    {
        if (choice.State.Owner != Store)
            throw new InvalidOperationException("Select the chat again in this profile.");
        using var lease = Claim(choice.Id);
        var saved = Store.ArchiveSelected(choice.State);
        RevokeSideJobs(choice.Id);
        ForgetTools(choice.Id);
        return new(saved, choice.Title);
    }

    public bool TryUndoArchive(ArchiveUndo archive)
    {
        if (archive.State.Owner != Store) return false;
        // A stale archive must not disarm a live reply in a since-restored chat.
        using var lease = Claim(archive.Id, arming: true);
        return Store.TryUndoArchive(archive.State);
    }
}
