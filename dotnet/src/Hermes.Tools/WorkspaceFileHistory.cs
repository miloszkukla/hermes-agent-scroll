using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Hermes.Core;

namespace Hermes.Tools;

/// <summary>One file in one live checkpoint. This metadata never contains the stored text.</summary>
public sealed record WorkspaceFileChange(
    string CheckpointId, string Path, DateTimeOffset CreatedAt, string Description,
    bool ExistedBefore, bool ExistsAfter, int? BeforeBytes);

/// <summary>Exact text for local operator review. A missing side differs from an unavailable comparison.</summary>
public sealed record WorkspaceFileVersion(
    WorkspaceFileChange Change,
    [property: JsonIgnore] string? BeforeText,
    [property: JsonIgnore] string? AfterText,
    [property: JsonIgnore] string? Diff,
    bool AfterAvailable)
{
    public override string ToString() => $"{Change.Path} ({Change.CheckpointId})";
}

internal sealed partial class WorkspaceFiles
{
    private string VersionPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path.Any(FileAccessPolicy.UnsafeControl) || Path.GetFileName(path) is "" or "." or ".." ||
            path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]).Contains(".."))
            throw new ArgumentException("Choose an exact file path without parent traversal.");
        FileAccessPolicy.RejectLinkedAncestors(scope.Root);
        if (!Directory.Exists(scope.Root))
            throw new IOException("The workspace no longer exists.");
        return scope.Resolve(path);
    }

    private WorkspaceFileChange Describe(Checkpoint entry, SavedFile file) => new(
        entry.Info.Id, scope.Relative(file.Path), entry.Info.CreatedAt, entry.Info.Description,
        file.Before != null, file.After != null, file.Before?.Length);

    internal IReadOnlyList<WorkspaceFileChange> FileHistory(string? path)
    {
        lock (CommitLock)
        {
            if (_closed || _history.Count == 0) return [];
            var full = path == null ? null : VersionPath(path);
            var changes = new List<WorkspaceFileChange>();
            for (var index = _history.Count - 1; index >= 0; index--)
                foreach (var file in _history[index].Files)
                    if (full == null || file.Path == full)
                        changes.Add(Describe(_history[index], file));
            return changes;
        }
    }

    private (int Index, SavedFile File) SelectVersion(string checkpointId, string path)
    {
        EnsureOpen();
        var index = _history.FindIndex(entry => entry.Info.Id == checkpointId);
        if (index >= 0)
        {
            var full = VersionPath(path);
            foreach (var file in _history[index].Files)
                if (file.Path == full && FileAccessPolicy.Stamp(scope.Root, directory: true) == file.BeforeState.Root)
                    return (index, file);
        }
        throw new InvalidOperationException("No matching file version is available in this chat.");
    }

    // Only the before bytes are retained. The next edit of this path can supply the after bytes
    // provided the original fingerprint agrees. A hand edit must never become part of this diff.
    private (bool Available, string? Content) ReadAfter(int index, SavedFile file, CancellationToken token)
    {
        if (file.After == null) return (true, null);
        byte[] bytes;
        UnixFileMode? mode;
        var next = _history.Skip(index + 1).SelectMany(entry => entry.Files)
            .FirstOrDefault(candidate => PathComparer.Equals(candidate.Path, file.Path));
        if (next != null)
        {
            if (next.Path != file.Path || next.Before == null || next.BeforeState != file.AfterState) return (false, null);
            bytes = next.Before;
            mode = next.Mode;
        }
        else
        {
            try
            {
                if (Capture(file.Path) != file.AfterState) return (false, null);
                bytes = scope.ReadBytes(file.Path, MaxFileBytes);
                mode = OperatingSystem.IsWindows() ? null : File.GetUnixFileMode(file.Path);
                if (Capture(file.Path) != file.AfterState) return (false, null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return (false, null);
            }
        }
        token.ThrowIfCancellationRequested();
        if (mode != file.After.Mode || Convert.ToHexString(SHA256.HashData(bytes)) != file.After.Digest)
            return (false, null);
        return (true, WorkspaceText.Decode(bytes, mode).Content);
    }

    // Keep an operator-selected preimage stable through the short, synchronous retention transaction.
    internal T WithVersion<T>(string checkpointId, string path, int limit,
        Func<WorkspaceFileChange, ReadOnlyMemory<byte>, long, T> select)
    {
        lock (CommitLock)
        {
            var (index, file) = SelectVersion(checkpointId, path);
            if (file.Before == null)
                throw new InvalidOperationException("This edit created a file. There are no earlier contents to retain.");
            if (file.Before.Length > limit)
                throw new InvalidOperationException("This earlier version is too large to retain for complete review.");
            return select(Describe(_history[index], file), file.Before, _revision);
        }
    }

    internal WorkspaceFileVersion InspectFile(string checkpointId, string path, CancellationToken token)
    {
        WorkspaceFileChange change;
        string? before, after;
        bool available;
        lock (CommitLock)
        {
            token.ThrowIfCancellationRequested();
            var (index, file) = SelectVersion(checkpointId, path);
            change = Describe(_history[index], file);
            before = file.Before == null ? null : WorkspaceText.Decode(file.Before, file.Mode).Content;
            (available, after) = ReadAfter(index, file, token);
        }
        token.ThrowIfCancellationRequested();
        var diff = available ? TextPatch.Diff(change.Path, before, after) : null;
        token.ThrowIfCancellationRequested();
        return new WorkspaceFileVersion(change, before, after, diff, available);
    }

    private string CopyDestination(string destination, SavedFile source)
    {
        var target = VersionPath(destination);
        if (PathComparer.Equals(source.Path, target) || Directory.Exists(target) || File.Exists(target))
            throw new IOException("Choose a new file name different from the original path. Existing files cannot be overwritten.");
        return target;
    }

    internal async Task<ToolResult> SaveVersionAsync(string checkpointId, string path, string destination,
        ApprovalHandler approve, CancellationToken token)
    {
        WorkspaceText copy;
        PathState destinationState;
        string target, source;
        long revision;
        lock (CommitLock)
        {
            token.ThrowIfCancellationRequested();
            var (_, file) = SelectVersion(checkpointId, path);
            if (file.Before == null)
                throw new InvalidOperationException("This edit created the file. It has no earlier contents to save.");
            target = CopyDestination(destination, file);
            destinationState = Capture(target);
            source = scope.Relative(file.Path);
            revision = _revision;
            // Keep the original text encoding and line endings, never executable or shared permissions.
            copy = WorkspaceText.Decode(file.Before, OperatingSystem.IsWindows() ? null : UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        var relative = scope.Relative(target);
        if (copy.Content.Length > TextPatch.MaxDiffLength)
            throw new InvalidOperationException("The earlier version is too large to review as a complete new file.");
        var diff = TextPatch.Diff(relative, null, copy.Content);
        var description = $"Save earlier version as {relative}";
        var details = $"From the version of {source} before checkpoint {checkpointId}\nNew file\n{target}\n\n" +
            "This creates a file in the project. Its contents will be accessible to workspace tools. The original is unchanged.\n\n" + diff;
        await ToolJson.ConfirmAsync(approve, new("save_version", description, details), token).ConfigureAwait(false);

        lock (CommitLock)
        {
            EnsureOpen();
            token.ThrowIfCancellationRequested();
            if (_revision != revision)
                throw new IOException("The checkpoint history changed during review. Inspect the file again.");
            var (_, file) = SelectVersion(checkpointId, path);
            if (CopyDestination(destination, file) != target || file.Before == null)
                throw new IOException("The selected file or destination changed during review.");
            var edit = new PatchFile(target, null, destinationState) { Current = copy };
            ApplyPrepared([edit]);
            _receipts.Remove(target);
            RecordCheckpoint(description, edit);
        }
        return new ToolResult($"Saved the earlier version as {relative}.");
    }
}
