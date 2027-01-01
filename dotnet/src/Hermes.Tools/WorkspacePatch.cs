using System.Text;
using Hermes.Core;

namespace Hermes.Tools;

internal sealed partial class WorkspaceFiles
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private sealed class PatchFile(string path, WorkspaceText? original)
    {
        internal string Path { get; } = path;
        internal WorkspaceText? Original { get; } = original;
        internal WorkspaceText? Current { get; set; } = original;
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
            var data = File.Exists(full) ? scope.ReadBytes(full, MaxFileBytes) : null;
            total += data?.Length ?? 0;
            if (total > 16 * 1024 * 1024)
                throw new ArgumentException("The files in one patch may total at most 16 MiB.");
            return files[full] = new PatchFile(full, data == null ? null : WorkspaceText.Load(full, data));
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
                continue;
            }
            if (file.Current == null)
                throw new FileNotFoundException("The patch source file does not exist.");
            if (op.Action == "Delete")
                file.Current = null;
            if (op.Action == "Update" && (op.Destination == null || op.Lines.Count > 0))
                file.Current = file.Current! with { Content = PatchBody.Update(file.Current!.Content, op.Lines, token) };
            if (op.Destination != null)
            {
                var dest = Load(op.Destination);
                if (dest.Current != null)
                    throw new IOException("The move destination is already occupied.");
                dest.Current = file.Current;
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
            _ = file.Current?.Encode();
            preview.AppendLine(TextPatch.Diff(name, file.Original?.Content, file.Current?.Content));
            if (preview.Length > 256 * 1024)
                throw new ArgumentException("Split the patch into smaller changes for review.");
            summary.AppendLine(WorkspaceText.ModelDiff(name, file.Original?.Content, file.Current?.Content));
        }
        var action = $"Apply changes to {changes.Length} file{(changes.Length == 1 ? "" : "s")}";
        await ToolJson.ConfirmAsync(approve, new("patch", action, $"{scope.Root}\n\n{preview}"), token).ConfigureAwait(false);
        lock (CommitLock)
        {
            EnsureOpen();
            token.ThrowIfCancellationRequested();
            foreach (var change in changes)
                if (!Unchanged(change.Path, change.Original))
                    throw new IOException("A patch target changed during approval. Review the current files before retrying.");
            ApplyPrepared(changes);
            RecordCheckpoint(action, changes);
            foreach (var file in changes)
                _receipts.Remove(file.Path);
        }
        return ToolJson.Result(new
        {
            success = true, diff = summary.ToString(),
            files_created = changes.Where(f => f.Original == null).Select(f => scope.Relative(f.Path)),
            files_deleted = changes.Where(f => f.Current == null).Select(f => scope.Relative(f.Path)),
            files_modified = changes.Where(f => f.Original != null && f.Current != null).Select(f => scope.Relative(f.Path))
        });
    }

    private bool Unchanged(string path, WorkspaceText? expected)
    {
        scope.Resolve(path);
        if (Directory.Exists(path))
            return false;
        if (expected == null || !File.Exists(path))
            return expected == null && !File.Exists(path);
        if (!OperatingSystem.IsWindows() && expected.Mode is { } mode && File.GetUnixFileMode(path) != mode)
            return false;
        return scope.ReadBytes(path, MaxFileBytes).AsSpan().SequenceEqual(expected.Encode());
    }

    private void ApplyPrepared(PatchFile[] changes)
    {
        var applied = new Stack<PatchFile>();
        try
        {
            foreach (var change in changes)
            {
                if (!Unchanged(change.Path, change.Original))
                    throw new IOException("File changed before the patch could be applied.");
                Save(change.Path, change.Current, change.Original != null);
                applied.Push(change);
            }
        }
        catch
        {
            // Recover only our own exact writes. An intervening external edit takes priority.
            while (applied.TryPop(out var change))
                if (Unchanged(change.Path, change.Current))
                    Save(change.Path, change.Original, change.Current != null);
            throw;
        }
    }

    private void Save(string path, WorkspaceText? text, bool replace)
    {
        if (text == null)
            File.Delete(scope.Resolve(path));
        else
            scope.WriteAtomic(path, text.Encode(), replace, text.Mode);
    }
}
