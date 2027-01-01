using System.Globalization;
using Hermes.Storage;

namespace Hermes.Application;

/// <summary>Negative values count from the most recent prompt. Positive values are one-based from the start.</summary>
public sealed record RewindCommand(int? Number, bool Fork)
{
    public static RewindCommand Parse(string command, string? arguments = null)
    {
        bool undo = command.Equals("/undo", StringComparison.OrdinalIgnoreCase);
        if (!undo && !command.Equals("/rewind", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose /undo or /rewind.");
        string[] fields = arguments?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) ?? [];
        if (fields.Length == 0) return new(undo ? -1 : null, false);
        bool fork = !undo && fields.Length == 2 && fields[0].Equals("fork", StringComparison.OrdinalIgnoreCase);
        if (fields.Length != 1 && !fork || !int.TryParse(fields[^1], NumberStyles.None, CultureInfo.InvariantCulture,
                out var number) || number == 0)
            throw new ArgumentException(undo ? "Use /undo [N] with a positive turn count. Use /rollback for files." :
                "Use /rewind, /rewind N or /rewind fork N with a positive prompt number.");
        return new(undo ? -number : number, fork);
    }
}

public sealed partial class AgentHost
{
    internal ApiRewindReceipt RewindApiChat(string id, string? expectedWorkspace, long targetMessageId, string operationId)
    {
        using var lease = Claim(id);
        var result = Store.ApiRewind(id, expectedWorkspace, targetMessageId, operationId);
        ForgetTools(id);
        return result;
    }

    /// <summary>Create an unsent edit before a selected private prompt, with the original history intact.</summary>
    public (SessionInfo Session, ReviewedWorkspaceInput? Input) BranchForRewind(PromptSelection selection,
        string? draft = null, ReviewedWorkspaceInput? review = null)
    {
        ArgumentNullException.ThrowIfNull(selection);
        using var lease = Claim(selection.SessionId);
        if (review == null) return (Store.BranchBefore(selection, draft), null);
        if (review.Saved || review.SessionId != selection.SessionId)
            throw new InvalidOperationException("Review the edited prompt and its current files before opening the branch.");
        var session = Store.Get(selection.SessionId) ?? throw new InvalidOperationException("Chat not found.");
        lock (_settingsLock)
        {
            if (ReviewProvider(session.Id).NeedsConfirmation) throw RouteChanged();
            CheckWorkspaceInput(review, session, review.Provider, review.Message);
            review.Claim();
            var child = Store.BranchBefore(selection, draft);
            return (child, new ReviewedWorkspaceInput(this, review.Settings, review.Provider, child.Id, review.Workspace,
                review.SessionModel, review.Message));
        }
    }
}
