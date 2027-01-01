using Hermes.Core;

namespace Hermes.Tools;

// Paths always use profile-relative forward slashes. A null image means the file is absent.
// Never persist the tool arguments or resolve their selectors a second time at approval.
internal sealed record LibraryFile(string Path, byte[]? Before, byte[]? After);

internal sealed record LibraryPlan(string Area, string Target, string? Category, string Action,
    LibraryFile[] Files, bool Teaching = false, string? Identity = null, int[]? MissingParents = null);

internal interface ILibraryInbox
{
    int StagedCount => 0;
    bool Enabled(string area);
    ToolResult Stage(LibraryPlan plan, CancellationToken token);
}

internal sealed class LibraryConflictException(string message) : IOException(message);
