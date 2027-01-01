using System.Security.Cryptography;
using System.Text;
using Hermes.Core;

namespace Hermes.Tools;

/// <summary>Operator-visible metadata only. The session keeps previous file bytes private.</summary>
public sealed record WorkspaceCheckpoint(
    string Id, string Description, DateTimeOffset CreatedAt, IReadOnlyList<string> Paths);

internal sealed partial class WorkspaceFiles
{
    private const int CheckpointCount = 20;
    private const int CheckpointBytes = 16 * 1024 * 1024;
    private readonly List<Checkpoint> _history = [];
    private long _historyBytes;
    private long _revision;
    private bool _closed;

    private sealed record Version(string Digest, UnixFileMode? Mode);
    private sealed record SavedFile(string Path, byte[]? Before, UnixFileMode? Mode, Version? After,
        PathState BeforeState, PathState AfterState);
    private sealed record Checkpoint(WorkspaceCheckpoint Info, SavedFile[] Files);

    internal IReadOnlyList<WorkspaceCheckpoint> Checkpoints
    {
        get
        {
            lock (CommitLock)
                return _history.Select(c => c.Info).Reverse().ToArray();
        }
    }

    private static UnixFileMode? FileModeFor(WorkspaceText text, bool written)
    {
        var mode = text.Mode;
        if (written && !OperatingSystem.IsWindows())
            mode = (mode ?? (UnixFileMode.UserRead | UnixFileMode.UserWrite)) & (UnixFileMode)0x1FF;
        return mode;
    }

    private static Version? Fingerprint(WorkspaceText? text, bool written = false) => text == null ? null :
        new Version(Convert.ToHexString(SHA256.HashData(text.Encode())), FileModeFor(text, written));

    // Undo and recovery publish fresh files. Only reconnect a surviving checkpoint that
    // already matched the historical state. Never bridge a gap left by an outside edit.
    private void Rebind(string path, PathState previous, WorkspaceText? text, PathState current)
    {
        if (previous == current) return;
        for (var index = _history.Count - 1; index >= 0; index--)
        {
            var files = _history[index].Files;
            var slot = Array.FindIndex(files, file => PathComparer.Equals(path, file.Path));
            if (slot < 0) continue;
            var saved = files[slot];
            if (saved.Path == path && saved.AfterState == previous && saved.After == Fingerprint(text))
            {
                files[slot] = saved with { AfterState = current };
                _revision++;
            }
            return;
        }
    }

    // Only successful commits add entries. Every caller owns CommitLock, including eviction and disposal.
    private void RecordCheckpoint(string description, params PatchFile[] changes)
    {
        if (!checkpoints) return;
        var snapshots = changes.Select(c => new SavedFile(c.Path, c.Original?.Encode(), c.Original?.Mode,
            Fingerprint(c.Current, written: true), c.OriginalState, c.PublishedState)).ToArray();
        var paths = Array.AsReadOnly(changes.Select(c => scope.Relative(c.Path)).ToArray());
        var info = new WorkspaceCheckpoint(Guid.NewGuid().ToString("N"), description, DateTimeOffset.UtcNow, paths);
        _history.Add(new Checkpoint(info, snapshots));
        _historyBytes += snapshots.Sum(c => (long)(c.Before?.Length ?? 0));
        _revision++;
        while (_history.Count > CheckpointCount || _historyBytes > CheckpointBytes)
            Forget(0);
    }

    private void Forget(int index)
    {
        foreach (var change in _history[index].Files)
        {
            if (change.Before == null) continue;
            _historyBytes -= change.Before.Length;
            Array.Clear(change.Before);
        }
        _history.RemoveAt(index);
    }

    private void EnsureOpen()
    {
        if (_closed) throw new InvalidOperationException("The workspace session has closed.");
    }

    internal void Close()
    {
        lock (CommitLock)
        {
            _closed = true;
            _receipts.Clear();
            _displayHashes.Clear();
            while (_history.Count > 0) Forget(_history.Count - 1);
        }
    }

    internal async Task<ToolResult> RestoreAsync(string? id, ApprovalHandler approve, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        long revision;
        int first, count;
        PatchFile[] plan;
        lock (CommitLock)
        {
            EnsureOpen();
            first = id == null ? _history.Count - 1 : _history.FindIndex(c => c.Info.Id == id);
            if (first < 0)
                throw new InvalidOperationException("No matching checkpoint is available in this chat.");
            revision = _revision;
            count = _history.Count - first;
            plan = RestorePlan(first, token);
        }

        var preview = new StringBuilder();
        var changes = plan.Where(file => file.Original != file.Current).OrderBy(file => file.Current == null).ToArray();
        foreach (var file in changes)
        {
            token.ThrowIfCancellationRequested();
            preview.AppendLine(TextPatch.Diff(scope.Relative(file.Path), file.Original?.Content, file.Current?.Content));
            if (preview.Length > 512 * 1024)
                throw new InvalidOperationException("The combined diff is too large to review. Undo a newer checkpoint first.");
        }
        if (changes.Length == 0)
            preview.AppendLine("The files already match this checkpoint. Only undo history will change.");
        var edits = count == 1 ? "one edit" : $"{count} edits";
        var details = $"{scope.Root}\n\nThis removes {count} checkpoint{(count == 1 ? "" : "s")} from this chat’s undo history.\n\n{preview}";
        await ToolJson.ConfirmAsync(approve, new("rollback", $"Undo {edits} in this workspace", details), token)
            .ConfigureAwait(false);

        lock (CommitLock)
        {
            EnsureOpen();
            token.ThrowIfCancellationRequested();
            if (_revision != revision || plan.Any(c => !Unchanged(c.Path, c.Original, c.OriginalState)))
                throw new IOException("The workspace or undo history changed during review. No files were restored.");
            ApplyPrepared(changes);
            foreach (var edit in plan) _receipts.Remove(edit.Path);
            while (_history.Count > first) Forget(_history.Count - 1);
            foreach (var edit in plan) Rebind(edit.Path, edit.TargetState, edit.Current, edit.PublishedState);
            _revision++;
        }
        return new ToolResult($"Undid {edits} across {changes.Length} file{(changes.Length == 1 ? "" : "s")}.");
    }

    private PatchFile[] RestorePlan(int first, CancellationToken token)
    {
        var files = new Dictionary<string, PatchFile>(PathComparer);
        // Replay in reverse in memory. An intervening manual edit breaks the chain even if the latest edit still matches.
        for (var index = _history.Count - 1; index >= first; index--)
        {
            foreach (var saved in _history[index].Files)
            {
                token.ThrowIfCancellationRequested();
                var path = VersionPath(saved.Path);
                if (!files.TryGetValue(path, out var file))
                {
                    if (Directory.Exists(path))
                        throw new IOException("A directory has replaced an edited file. No files were restored.");
                    files.Add(path, file = LoadFile(path, out _));
                }
                if (path != file.Path || file.TargetState != saved.AfterState || Fingerprint(file.Current) != saved.After)
                    throw new IOException($"The file {scope.Relative(path)} changed outside these edits. No files were restored.");
                file.Current = saved.Before == null ? null : WorkspaceText.Decode(saved.Before, saved.Mode);
                file.TargetState = saved.BeforeState;
            }
        }
        return files.Values.ToArray();
    }
}
