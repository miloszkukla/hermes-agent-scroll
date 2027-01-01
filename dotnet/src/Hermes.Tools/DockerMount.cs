using System.Diagnostics;

namespace Hermes.Tools;

internal sealed partial class FileAccessPolicy
{
    // A bind mount exposes its entire tree. A name filter on read_file cannot protect files once they are mounted.
    internal void ValidateDockerMount(string executable, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var root = Resolve(".");
        static bool ContainsPath(string folder, string path) =>
            Within(folder, Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), StringComparison.OrdinalIgnoreCase);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!Directory.Exists(root) || Path.GetPathRoot(root) == root ||
            root.IndexOfAny([',', '"']) >= 0 || root.Any(char.IsControl) ||
            OperatingSystem.IsWindows() && root.StartsWith(@"\\", StringComparison.Ordinal) ||
            home.Length > 0 && ContainsPath(root, home) || ContainsPath(root, Path.GetTempPath()) ||
            _excluded != null && ContainsPath(root, _excluded))
            throw new UnauthorizedAccessException("Choose a project folder that excludes user homes, profiles and the temporary directory.");

        // A linked profile ancestor would invalidate the lexical overlap checks above.
        for (var profile = _excluded == null ? null : new DirectoryInfo(_excluded); profile != null; profile = profile.Parent)
            RejectLink(profile.FullName);
        if (ContainsPath(root, executable) || _excluded != null && ContainsPath(_excluded, executable))
            throw new UnauthorizedAccessException("Use a Docker CLI installed outside the project and profile directories.");
        if (!File.Exists(executable))
            throw new FileNotFoundException("The configured Docker CLI was not found. Configure its absolute path.");
        RejectLink(executable);
        for (var parent = Directory.GetParent(executable); parent != null; parent = parent.Parent)
            RejectLink(parent.FullName);
        if (!IsRegular(executable))
            throw new UnauthorizedAccessException("Use an ordinary Docker CLI executable without additional file links.");
        for (var parent = new DirectoryInfo(root); parent != null; parent = parent.Parent)
        {
            RejectLink(parent.FullName);
            if (parent.Parent != null && IsRestricted(parent.Name))
                throw new UnauthorizedAccessException("A protected folder cannot be mounted in Docker.");
        }

        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(root));
        var elapsed = Stopwatch.StartNew();
        var count = 0;
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
        while (pending.TryPop(out var folder))
        {
            RejectLink(folder.FullName);
            foreach (var item in folder.EnumerateFileSystemInfos("*", options))
            {
                token.ThrowIfCancellationRequested();
                if (++count > 100_000 || elapsed.Elapsed > TimeSpan.FromSeconds(15))
                    throw new IOException("The workspace is too large to check before mounting. Choose a smaller project folder.");
                if (item.Attributes.HasFlag(FileAttributes.ReparsePoint) || item.LinkTarget != null)
                    throw new UnauthorizedAccessException("Docker workspace mounts cannot contain symbolic links or reparse points.");
                if (IsRestricted(item.Name) && item.Name is not (".git" or ".hg" or ".svn"))
                    throw new UnauthorizedAccessException("Docker refused a workspace containing protected files or credentials.");
                if (item is DirectoryInfo directory)
                    pending.Push(directory);
                else if (!IsRegular(item.FullName))
                    throw new UnauthorizedAccessException("Docker workspace mounts cannot contain special files or additional file links.");
            }
        }
    }
}
