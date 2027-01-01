using System.Text.Json.Serialization;
using Hermes.Core;
using Microsoft.Win32.SafeHandles;
using FileStamp = Hermes.Tools.FileAccessPolicy.FileStamp;
using IOPath = System.IO.Path;

namespace Hermes.Tools;

public sealed class AgentsFileDeclinedException() : UnauthorizedAccessException("AGENTS.md was not approved. Nothing was saved.");

/// <summary>One operator-owned snapshot of the selected project's AGENTS.md. No caller-supplied filename.</summary>
public sealed partial class AgentsFile : IDisposable
{
    public const int MaxBytes = 64 * 1024;
    private readonly Lock _gate = new();
    private readonly object _previewKey = new();
    private readonly List<Folder> _folders = [];
    private readonly WorkspaceText _source;
    private readonly Region? _region;
    private readonly Entry? _original;
    private bool _disposed;
    private bool _published;
    private bool _publishing;

    public string Path { get; }
    [JsonIgnore] public string? Existing => _original == null ? null : _source.Content;
    [JsonIgnore] public string? ManagedBody => _region == null ? null : _source.Content[_region.From.._region.To];

    private sealed record Folder(string Path, FileStamp Identity, SafeFileHandle Handle);
    private Folder Project => _folders[^1];

    // Bind all staged names to the checked directory even when the visible project moves.
    private string Local(string name) => IOPath.Join(OperatingSystem.IsLinux()
        ? $"/proc/self/fd/{Project.Handle.DangerousGetHandle()}" : Project.Path, name);
    private string Target => Local("AGENTS.md");

    public static AgentsFile Capture(string workspace, string profileHome, CancellationToken token = default) =>
        new(workspace, profileHome, token);

    private AgentsFile(string workspace, string profileHome, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(profileHome);
        _ = Utf8.GetByteCount(workspace);
        _ = Utf8.GetByteCount(profileHome);
        if (!IOPath.IsPathFullyQualified(workspace) ||
            workspace.Any(c => FileAccessPolicy.UnsafeControl(c) || c is '\u2028' or '\u2029') ||
            workspace.Split([IOPath.DirectorySeparatorChar, IOPath.AltDirectorySeparatorChar]).Contains(".."))
            throw new UnauthorizedAccessException("Select an unambiguous local project folder.");

        string root = IOPath.TrimEndingDirectorySeparator(IOPath.GetFullPath(workspace));
        if (IOPath.GetDirectoryName(root) == null || OperatingSystem.IsWindows() && root.StartsWith(@"\\", StringComparison.Ordinal))
            throw new UnauthorizedAccessException("Select a local project folder.");
        string home = IOPath.TrimEndingDirectorySeparator(IOPath.GetFullPath(profileHome));
        string? parent = IOPath.GetDirectoryName(home);
        var excluded = string.Equals(IOPath.GetFileName(parent), "profiles", StringComparison.OrdinalIgnoreCase) ? parent : home;
        var scope = new FileAccessPolicy(root, excluded);
        try
        {
            var chain = new Stack<string>();
            for (var entry = new DirectoryInfo(root); entry != null; entry = entry.Parent)
            {
                if (chain.Count >= 128 || entry.Parent != null && FileAccessPolicy.IsRestricted(entry.Name))
                    throw new UnauthorizedAccessException("Choose a project outside protected directories.");
                chain.Push(entry.FullName);
            }
            foreach (var path in chain)
            {
                var stamp = FileAccessPolicy.Stamp(path, directory: true);
                _folders.Add(new(path, stamp, FileAccessPolicy.HoldPlanFolder(path, stamp)));
            }
            Path = scope.Resolve("AGENTS.md");
            if (!Missing(Target))
            {
                _original = Entry.Open(Target);
                _source = WorkspaceText.Decode(_original.Bytes, _original.Mode);
                CheckText(_source.Content);
                _region = ManagedRegion(_source.Content);
            }
            else _source = WorkspaceText.New("");
            token.ThrowIfCancellationRequested();
            VerifyCore();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static bool Missing(string path)
    {
        try { File.GetAttributes(path); }
        catch (FileNotFoundException) { return true; }
        return false;
    }

    private static IOException Changed() => new("The project or AGENTS.md changed. Review a new snapshot.");

    private void VerifyProject()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_published) throw new InvalidOperationException("Capture AGENTS.md again before making another change.");
        foreach (var folder in _folders)
            if (FileAccessPolicy.Stamp(folder.Path, directory: true) != folder.Identity)
                throw Changed();
        if (_original == null) CheckLowercaseAlias();
    }

    private void CheckLowercaseAlias()
    {
        // The context loader prefers AGENTS.md to agents.md. A new file must not hide a
        // maintainer's existing lowercase instructions. After creation, either spelling can
        // legitimately refer to our single file on a case-insensitive volume.
        string lower = Local("agents.md");
        if (Missing(lower)) return;
        if (!Missing(Target) && FileAccessPolicy.Stamp(lower) == FileAccessPolicy.Stamp(Target)) return;
        throw new IOException("A separate agents.md already exists. Review the filename before creating AGENTS.md.");
    }

    private void VerifyCore()
    {
        VerifyProject();
        if (_original != null) _original.Check(Target);
        else if (!Missing(Target)) throw Changed();
    }

    public void Verify()
    {
        lock (_gate) VerifyCore();
    }

    public Task<string> WriteAsync(AgentsFilePreview preview, ApprovalHandler approve, Action? verify = null,
        CancellationToken token = default) => WriteCheckedAsync(preview, approve, verify, null, token);

    internal async Task<string> WriteCheckedAsync(AgentsFilePreview preview, ApprovalHandler approve,
        Action? verify, Action? afterPublish, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(preview);
        ArgumentNullException.ThrowIfNull(approve);
        if (!preview.BelongsTo(_previewKey)) throw new ArgumentException("Review this project's own AGENTS.md preview.");
        verify?.Invoke();
        Verify();
        token.ThrowIfCancellationRequested();
        if (!preview.Changed) return Path;
        string operation = _original == null ? "Create" : "Update";
        var request = new ApprovalRequest("save_instructions", $"{operation} {Path}",
            $"Changes to AGENTS.md\n\n{preview.Diff}\nComplete AGENTS.md\n\n{preview.Markdown}");
        bool approved = await approve(request, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!approved) throw new AgentsFileDeclinedException();
        verify?.Invoke();
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            VerifyCore();
            if (_publishing) throw new InvalidOperationException("AGENTS.md is already being published.");
            _publishing = true;
            try
            {
                Publish((_source with { Content = preview.Markdown }).Encode(), verify, afterPublish, token);
                _published = true;
            }
            finally { _publishing = false; }
        }
        return Path;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_publishing) throw new InvalidOperationException("AGENTS.md is being published.");
            _disposed = true;
            _original?.Dispose();
            foreach (var folder in _folders) folder.Handle.Dispose();
        }
    }

    private sealed class Entry(SafeFileHandle pin, FileStamp stamp, byte[] bytes, UnixFileMode? mode) : IDisposable
    {
        internal byte[] Bytes => bytes;
        internal UnixFileMode? Mode => mode;

        internal static Entry Open(string path)
        {
            var current = FileAccessPolicy.Stamp(path);
            var held = FileAccessPolicy.PinInstructions(path, current);
            try
            {
                UnixFileMode? permissions = OperatingSystem.IsWindows() ? null : File.GetUnixFileMode(held);
                const UnixFileMode unsafeBits = UnixFileMode.SetUser | UnixFileMode.SetGroup | UnixFileMode.StickyBit |
                    UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
                if (File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly) ||
                    permissions is { } bits && (bits & unsafeBits) != 0)
                    throw new UnauthorizedAccessException("Choose a writable, non-executable AGENTS.md.");
                return new(held, current, FileAccessPolicy.ReadInstructions(path, held, current), permissions);
            }
            catch
            {
                held.Dispose();
                throw;
            }
        }

        internal void Check(string path)
        {
            if (FileAccessPolicy.Stamp(path) != stamp || !OperatingSystem.IsWindows() && File.GetUnixFileMode(pin) != mode ||
                !FileAccessPolicy.ReadInstructions(path, pin, stamp).AsSpan().SequenceEqual(bytes))
                throw Changed();
        }

        public void Dispose()
        {
            pin.Dispose();
            Array.Clear(bytes);
        }
    }
}
