using System.Globalization;
using System.Text;
using Hermes.Core;
using Microsoft.Win32.SafeHandles;
using FileStamp = Hermes.Tools.FileAccessPolicy.FileStamp;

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

        using var destination = new Destination(workspace, profileHome);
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

    private sealed class Destination : IDisposable
    {
        private sealed record Folder(string Path, FileStamp Identity, SafeFileHandle Handle);
        private readonly List<Folder> _held = [];
        private readonly string _workspace;
        private readonly string[] _folders;
        internal string Target { get; }

        internal Destination(string workspace, string profileHome)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(workspace);
            ArgumentException.ThrowIfNullOrWhiteSpace(profileHome);
            _ = Utf8.GetByteCount(workspace);
            _ = Utf8.GetByteCount(profileHome);
            if (!Path.IsPathFullyQualified(workspace) ||
                workspace.Any(c => FileAccessPolicy.UnsafeControl(c) || c is '\u2028' or '\u2029') ||
                workspace.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]).Contains(".."))
                throw new UnauthorizedAccessException("Select an unambiguous local workspace.");
            _workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
            if (OperatingSystem.IsWindows() && _workspace.StartsWith(@"\\", StringComparison.Ordinal))
                throw new UnauthorizedAccessException("Select a local drive for plan files.");
            var metadata = Path.Combine(_workspace, ".hermes");
            _folders = [metadata, Path.Combine(metadata, "plans")];

            // Match WorkspaceTools' exclusion of the current profile and all named sibling profiles.
            var home = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profileHome));
            var parent = Path.GetDirectoryName(home);
            var excluded = new FileAccessPolicy(string.Equals(Path.GetFileName(parent), "profiles",
                StringComparison.OrdinalIgnoreCase) ? parent! : home);
            if (excluded.Includes(_workspace) || excluded.Includes(_folders[1]))
                throw new UnauthorizedAccessException("Choose a project outside the profile folder.");

            string date = DateTime.UtcNow.ToString("yyyy-MM-dd_HHmmss", CultureInfo.InvariantCulture);
            Target = Path.Combine(_folders[1], $"{date}-plan-{Guid.NewGuid():N}.md");
        }

        internal void Capture()
        {
            var chain = new Stack<string>();
            for (var entry = new DirectoryInfo(_workspace); entry != null; entry = entry.Parent)
            {
                if (chain.Count >= 128 || entry.Parent != null && FileAccessPolicy.IsRestricted(entry.Name))
                    throw new UnauthorizedAccessException("Select a regular project outside protected directories.");
                chain.Push(entry.FullName);
            }
            foreach (var path in chain) Hold(path);
            foreach (var path in _folders)
            {
                if (Missing(path)) break;
                Hold(path);
            }
            Verify();
        }

        private void Hold(string path)
        {
            var identity = FileAccessPolicy.Stamp(path, directory: true);
            _held.Add(new(path, identity, FileAccessPolicy.HoldPlanFolder(path, identity)));
        }

        private static bool Missing(string path)
        {
            try { File.GetAttributes(path); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return true; }
            return false;
        }

        private void Verify(bool requireVacant = true)
        {
            foreach (var folder in _held)
                if (FileAccessPolicy.Stamp(folder.Path, directory: true) != folder.Identity)
                    throw new IOException("The workspace or a plan folder changed during review.");
            if (!requireVacant) return;
            foreach (var path in _folders)
                if (!_held.Any(f => f.Path == path) && !Missing(path))
                    throw new IOException("A plan folder appeared during review. Review it again.");
            if (!Missing(Target)) throw new IOException("Refusing to overwrite an existing plan.");
        }

        internal void Publish(byte[] bytes, Action? beforePublish, CancellationToken token)
        {
            Verify();
            int original = _held.Count;
            try
            {
                foreach (string path in _folders)
                {
                    if (_held.Any(f => f.Path == path)) continue;
                    token.ThrowIfCancellationRequested();
                    FileAccessPolicy.CreatePlanFolder(_held[^1].Handle, path);
                    Hold(path);
                    Verify();
                }
                Write(bytes, beforePublish, token);
            }
            catch
            {
                // Remove only empty, newly created directories that still belong to this operation.
                while (_held.Count > original)
                {
                    try
                    {
                        Verify(requireVacant: false);
                        var created = _held[^1];
                        Directory.Delete(created.Path, recursive: false);
                        created.Handle.Dispose();
                        _held.RemoveAt(_held.Count - 1);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { break; }
                }
                throw;
            }
        }

        private void Write(byte[] bytes, Action? beforePublish, CancellationToken token)
        {
            // Keep a handle to the exact staged file through the create-new move. Linux can also
            // anchor the temporary name and cleanup to the held directory if its path is renamed.
            var folder = _held[^1];
            string root = OperatingSystem.IsLinux() ? $"/proc/self/fd/{folder.Handle.DangerousGetHandle()}" : folder.Path;
            string staged = Path.Combine(root, ".hermes-tmp-" + Guid.NewGuid().ToString("N"));
            string final = Path.Combine(root, Path.GetFileName(Target));
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.Delete };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var stream = new FileStream(staged, options);
            bool moved = false;
            try
            {
                Verify();
                Check(staged);
                token.ThrowIfCancellationRequested();
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
                beforePublish?.Invoke();
                token.ThrowIfCancellationRequested();
                Verify();
                Check(staged);
                VerifyBytes();
                token.ThrowIfCancellationRequested();
                File.Move(staged, final, overwrite: false);
                moved = true;
                Verify(requireVacant: false);
                Check(Target);
                VerifyBytes();
                Check(Target);
                token.ThrowIfCancellationRequested();
            }
            catch
            {
                try
                {
                    if (!OperatingSystem.IsLinux()) Verify(requireVacant: false);
                    string owned = moved ? final : staged;
                    // A hand edit after publication belongs to the operator, even on the same inode.
                    if (moved) VerifyBytes();
                    Check(owned);
                    File.Delete(owned);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                throw;
            }

            void Check(string path) => FileAccessPolicy.CheckPlanHandle(stream.SafeFileHandle, FileAccessPolicy.Stamp(path));

            void VerifyBytes()
            {
                stream.Position = 0;
                var copy = new byte[bytes.Length];
                stream.ReadExactly(copy);
                if (stream.ReadByte() != -1 || !bytes.AsSpan().SequenceEqual(copy))
                    throw new IOException("The staged plan no longer matches the approved text.");
            }
        }

        public void Dispose()
        {
            foreach (var folder in _held) folder.Handle.Dispose();
        }
    }
}
