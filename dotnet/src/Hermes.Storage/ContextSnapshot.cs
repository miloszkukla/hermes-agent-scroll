using Hermes.Core;

namespace Hermes.Storage;

internal sealed record ContextSnapshot(SessionInfo Session, IReadOnlyList<ChatMessage> Active,
    IReadOnlySet<long> Summaries, int CompactedMessages, LocalPrompt? Prompt)
{
    internal UsageReport? Usage { get; init; }
    internal SessionRoute? ReportRoute { get; init; }
}

public sealed partial class SessionStore
{
    // One scoped transaction keeps the visibility counts and active rows consistent during a concurrent append or cut.
    internal ContextSnapshot ReadContext(string id, bool workspaceOnly, string? expectedWorkspace, CancellationToken token,
        bool privateReport = false, bool includeUsage = true) =>
        Read(tx =>
        {
            token.ThrowIfCancellationRequested();
            var session = Require(tx, id);
            if (privateReport && session.ApiManaged) throw Missing();
            if (workspaceOnly && session.Workspace != expectedWorkspace)
                throw new InvalidOperationException("The selected conversation belongs to a different workspace.");
            var summaries = new HashSet<long>();
            var rows = new List<ChatMessage>();
            var compacted = session.MessageCount;
            foreach (var row in Rows(tx, id, "m.active=1"))
            {
                token.ThrowIfCancellationRequested();
                if (row.Visible) compacted--;
                if (row.SummaryFor > 0) summaries.Add(row.Message.Sequence);
                rows.Add(row.Message);
            }
            var prompt = !workspaceOnly && !session.ApiManaged && rows.FirstOrDefault() is { Role: "system", Sequence: > 0 }
                ? ReadPrompt(tx, id, rows[0].Sequence) : null;
            // The context window and counters must describe the same committed chat. Never
            // combine a selected history with profile-wide totals or gateway-owned rows.
            return new ContextSnapshot(session, rows, summaries, compacted, prompt)
            {
                Usage = privateReport && includeUsage ? Usage(null, null, false, tx, id) : null,
                ReportRoute = privateReport ? Route(tx, id) : null
            };
        });
}
