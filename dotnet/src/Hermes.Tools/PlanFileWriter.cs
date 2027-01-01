using System.Globalization;
using System.Text;
using Hermes.Core;

namespace Hermes.Tools;

public sealed class PlanDeclinedException() : UnauthorizedAccessException("The plan was not approved. Nothing was saved.");

/// <summary>Operator-only creation of an approved Markdown plan. No model-facing tool can choose a path here.</summary>
public static class PlanFileWriter
{
    public const int MaxBytes = 128 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Lock Commit = new();

    public static Task<string> WriteAsync(string workspace, string profileHome, string markdown, ApprovalHandler approve,
        CancellationToken token = default) => WriteCheckedAsync(workspace, profileHome, markdown, approve, null, token);

    internal static async Task<string> WriteCheckedAsync(string workspace, string profileHome, string markdown,
        ApprovalHandler approve, Action? beforePublish, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(approve);
        ArgumentException.ThrowIfNullOrWhiteSpace(markdown);
        if (markdown.Length > MaxBytes || markdown.Any(c => c is not ('\r' or '\n' or '\t') && FileAccessPolicy.UnsafeControl(c)) ||
            Utf8.GetByteCount(markdown) > MaxBytes)
            throw new ArgumentException("Choose a readable Markdown plan of up to 128 KiB without hidden controls.");

        using var destination = Prepare(workspace, profileHome);
        destination.Capture();
        token.ThrowIfCancellationRequested();
        var request = new ApprovalRequest("save_plan", $"Save plan as {destination.Target}", markdown);
        bool approved = await approve(request, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!approved) throw new PlanDeclinedException();

        lock (Commit)
        {
            token.ThrowIfCancellationRequested();
            destination.Publish(Utf8.GetBytes(markdown), beforePublish, token);
        }
        return destination.Target;
    }

    private static ReviewedDestination Prepare(string workspace, string profileHome)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(profileHome);
        _ = Utf8.GetByteCount(workspace);
        _ = Utf8.GetByteCount(profileHome);
        if (!Path.IsPathFullyQualified(workspace) ||
            workspace.Any(c => FileAccessPolicy.UnsafeControl(c) || c is '\u2028' or '\u2029') ||
            workspace.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]).Contains(".."))
            throw new UnauthorizedAccessException("Select an unambiguous local workspace.");
        workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        if (OperatingSystem.IsWindows() && workspace.StartsWith(@"\\", StringComparison.Ordinal))
            throw new UnauthorizedAccessException("Select a local drive for plan files.");

        // Match WorkspaceTools' exclusion of the current profile and all named sibling profiles.
        var home = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profileHome));
        var parent = Path.GetDirectoryName(home);
        var excluded = new FileAccessPolicy(string.Equals(Path.GetFileName(parent), "profiles",
            StringComparison.OrdinalIgnoreCase) ? parent! : home);
        if (excluded.Includes(workspace) || excluded.Includes(Path.Combine(workspace, ".hermes", "plans")))
            throw new UnauthorizedAccessException("Choose a project outside the profile folder.");

        string date = DateTime.UtcNow.ToString("yyyy-MM-dd_HHmmss", CultureInfo.InvariantCulture);
        return new ReviewedDestination(workspace, $"{date}-plan-{Guid.NewGuid():N}.md", ".hermes", "plans");
    }
}
