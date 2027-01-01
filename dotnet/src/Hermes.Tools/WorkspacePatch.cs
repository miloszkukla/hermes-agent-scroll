using System.Text;
using Hermes.Core;
using FileStamp = Hermes.Tools.FileAccessPolicy.FileStamp;

namespace Hermes.Tools;

internal sealed partial class WorkspaceFiles
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly record struct PathState(FileStamp Root, FileStamp? Parent, FileStamp? File);

    private sealed class PatchFile(string path, WorkspaceText? original, PathState state)
    {
        internal string Path { get; } = path;
        internal WorkspaceText? Original { get; } = original;
        internal WorkspaceText? Current { get; set; } = original;
        internal PathState OriginalState { get; } = state;
        internal PathState TargetState { get; set; } = state;
        internal PathState PublishedState { get; set; } = state;
        private string? _originalHash;
        internal string? OriginalHash => Original == null ? null : _originalHash ??= Digest(Original.Encode());
        // A move carries the read requirement of its source through any later updates.
        internal string? ReadSource { get; set; } = original == null ? null : path;
    }

    private async Task<ToolResult> ApplyPatchAsync(string patch, ApprovalHandler approve, CancellationToken token)
    {
        var files = new Dictionary<string, PatchFile>(PathComparer);
        long total = 0;
        PatchFile Load(string path)
        {
            if (Path.GetFileName(path) is "" or "." or "..")
                throw new ArgumentException("Specify a file name in every patch operation.");
            var full = scope.Resolve(path);
            if (files.TryGetValue(full, out var cached))
                return cached.Path == full ? cached : throw new ArgumentException("Use one spelling for each file.");
            if (Directory.Exists(full))
                throw new IOException("A patch target is a directory.");
            var change = LoadFile(full, out var data);
            total += data?.Length ?? 0;
            if (total > 16 * 1024 * 1024)
                throw new ArgumentException("The files in one patch may total at most 16 MiB.");
            return files[full] = change;
        }

        foreach (var op in PatchBody.Parse(patch))
        {
            token.ThrowIfCancellationRequested();
            var file = Load(op.Path);
            if (op.Action == "Add")
            {
                if (file.Current != null)
                    throw new IOException("Add File needs a new path. Use Update File to change an existing file.");
                file.Current = WorkspaceText.New(string.Join('\n', op.Lines.Select(line => line[1..])));
                file.ReadSource = null;
                continue;
            }
            if (file.Current == null)
                throw new FileNotFoundException("The patch source file does not exist.");
            if (op.Action == "Delete")
                file.Current = null;
            if (op.Action == "Update" && (op.Destination == null || op.Lines.Count > 0))
            {
                WorkspaceCandidate.CheckTarget(file.Path, file.Original?.Content);
                file.Current = file.Current! with { Content = PatchBody.Update(file.Current!.Content, op.Lines, token) };
            }
            if (op.Destination != null)
            {
                var dest = Load(op.Destination);
                if (dest.Current != null)
                    throw new IOException("The move destination is already occupied.");
                dest.Current = file.Current;
                dest.ReadSource = file.ReadSource;
                file.Current = null;
            }
        }

        var changes = files.Values.Where(f => f.Original != f.Current).OrderBy(f => f.Current == null).ToArray();
        if (changes.Length == 0)
            return ToolJson.Result(new { success = true, no_change = true });

        var preview = new StringBuilder();
        var summary = new StringBuilder();
        foreach (var file in changes)
        {
            var name = scope.Relative(file.Path);
            if (file.Current != null)
                ValidateCandidate(file.Path, file.Original?.Content, file.Current.Content, token);
            _ = file.Current?.Encode();
            preview.AppendLine(TextPatch.Diff(name, file.Original?.Content, file.Current?.Content));
            if (preview.Length > 256 * 1024)
                throw new ArgumentException("Split the patch into smaller changes for review.");
            summary.AppendLine(WorkspaceText.ModelDiff(name, file.Original?.Content, file.Current?.Content));
        }
        var action = $"Apply changes to {changes.Length} file{(changes.Length == 1 ? "" : "s")}";
        var warning = PatchWarning(changes.Select(file => (file.Path, file.OriginalHash)));
        var explanation = warning == null ? "" : $"{warning}\n\n";
        await ToolJson.ConfirmAsync(approve, new("patch", action, $"{scope.Root}\n\n{explanation}{preview}"), token).ConfigureAwait(false);
        lock (CommitLock)
        {
            EnsureOpen();
            token.ThrowIfCancellationRequested();
            foreach (var change in changes)
                if (!Unchanged(change.Path, change.Original, change.OriginalState))
                    throw new IOException("A patch target changed during approval. Review the current files before retrying.");
            var known = changes.Where(file => file.Current != null &&
                (file.ReadSource == null || CurrentRead(file.ReadSource, files[file.ReadSource].OriginalHash!))).ToArray();
            ApplyPrepared(changes);
            RecordCheckpoint(action, changes);
            foreach (var file in changes)
                _receipts.Remove(file.Path);
            foreach (var file in known)
                Remember(file.Path, new(Digest(file.Current!.Encode()), true));
        }
        return ToolJson.Result(new
        {
            success = true, verified = true, diff = summary.ToString(), _warning = warning,
            files_created = changes.Where(f => f.Original == null).Select(f => scope.Relative(f.Path)),
            files_deleted = changes.Where(f => f.Current == null).Select(f => scope.Relative(f.Path)),
            files_modified = changes.Where(f => f.Original != null && f.Current != null).Select(f => scope.Relative(f.Path))
        });
    }

    private PathState Capture(string path)
    {
        FileAccessPolicy.RejectLinkedAncestors(scope.Root);
        var root = FileAccessPolicy.Stamp(scope.Root, directory: true);
        scope.Resolve(path);
        if (Directory.Exists(path))
            throw new IOException("A directory has replaced an edited file.");
        var parent = Path.GetDirectoryName(path)!;
        return new(root, Directory.Exists(parent) ? FileAccessPolicy.Stamp(parent, directory: true) : null,
            File.Exists(path) ? FileAccessPolicy.Stamp(path) : null);
    }

    private PatchFile LoadFile(string path, out byte[]? bytes)
    {
        var state = Capture(path);
        bytes = state.File == null ? null : scope.ReadBytes(path, MaxFileBytes);
        var text = bytes == null ? null : WorkspaceText.Load(path, bytes);
        if (Capture(path) != state)
            throw new IOException("The file changed during the read. Try again.");
        return new(path, text, state);
    }

    private bool Unchanged(string path, WorkspaceText? expected, PathState state, bool written = false)
    {
        var actual = Capture(path);
        // A new destination can acquire a parent when this batch creates directories.
        if (actual.Root != state.Root || actual.File != state.File || state.Parent != null && actual.Parent != state.Parent)
            return false;
        if (expected == null || actual.File == null)
            return expected == null && actual.File == null;
        if (!OperatingSystem.IsWindows() && File.GetUnixFileMode(path) != FileModeFor(expected, written))
            return false;
        return scope.ReadBytes(path, MaxFileBytes).AsSpan().SequenceEqual(expected.Encode()) && Capture(path) == actual;
    }

    private void ApplyPrepared(PatchFile[] changes)
    {
        var applied = new Stack<Action>();
        try
        {
            foreach (var change in changes)
            {
                change.PublishedState = Save(change.Path, change.Current, change.Original, change.OriginalState);
                applied.Push(() => Recover(change));
                if (!Unchanged(change.Path, change.Current, change.PublishedState, written: true))
                    throw new IOException("Could not verify a file after saving. Inspect the affected paths before retrying.");
            }
        }
        catch (Exception failure)
        {
            RecoverWrites(applied, failure);
            throw;
        }
    }

    // Recover only our own exact writes. An intervening external edit takes priority.
    private void Recover(PatchFile change)
    {
        _receipts.Remove(change.Path);
        var recovered = Save(change.Path, change.Original, change.Current, change.PublishedState, recovering: true);
        if (!Unchanged(change.Path, change.Original, recovered, written: true))
            throw new IOException("Could not verify the recovered file.");
        Rebind(change.Path, change.OriginalState, change.Original, recovered);
    }

    internal static void RecoverWrites(Stack<Action> applied, Exception failure)
    {
        var incomplete = 0;
        while (applied.TryPop(out var recover))
        {
            try
            {
                recover();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            {
                // One unsafe path must not prevent recovery of independent files.
                incomplete++;
            }
        }
        if (incomplete != 0)
            throw new IOException($"Could not fully recover the interrupted edit ({incomplete} failed). Inspect the affected files before retrying. Undo history was retained.", failure);
    }

    private PathState Save(string path, WorkspaceText? text, WorkspaceText? expected, PathState state, bool recovering = false)
    {
        void Verify()
        {
            if (!Unchanged(path, expected, state, written: recovering))
                throw new IOException("The file changed before saving. Inspect it before retrying.");
        }

        Verify();
        if (text == null)
        {
            File.Delete(path);
            return state with { File = null };
        }
        var published = scope.WriteAtomic(path, text.Encode(), expected != null, FileModeFor(text, written: true), () =>
        {
            Verify();
            if (state.Parent == null)
                state = state with { Parent = FileAccessPolicy.Stamp(Path.GetDirectoryName(path)!, directory: true) };
        });
        return state with { File = published };
    }
}
