using System.Globalization;
using Hermes.LocalModels;
using Hermes.Tools;
using Microsoft.Win32.SafeHandles;
using static Hermes.Tools.FileAccessPolicy;

namespace Hermes.Application;

/// <summary>Pin one profile's storage chain through approval, copying and exclusive publication.</summary>
internal sealed class ModelFolder : IDisposable
{
    private sealed record Pin(string Path, FileStamp Stamp, SafeFileHandle Handle);
    private readonly List<Pin> _pins = [];
    private readonly string _folder;
    private Pin Current => _pins[^1];
    internal string StoragePath => Current.Path;
    private const int ModelLimit = 64;
    private const string Changed = "The model destination changed. Review it again.";

    internal ModelFolder(string home)
    {
        if (!Path.IsPathFullyQualified(home) || home.StartsWith(@"\\", StringComparison.Ordinal) ||
            home.StartsWith("//", StringComparison.Ordinal))
            throw new ArgumentException("Select a local profile folder.");
        _folder = Path.Join(home, "models");
        var parents = new Stack<string>();
        for (var entry = new DirectoryInfo(home); entry != null; entry = entry.Parent)
        {
            if (parents.Count >= 128)
                throw new IOException("The profile path is too deep.");
            parents.Push(entry.FullName);
        }
        try
        {
            foreach (var path in parents) Hold(path);
            if (Exists(_folder)) Hold(_folder);
            Verify();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void Hold(string path)
    {
        var stamp = Stamp(path, directory: true);
        var handle = OperatingSystem.IsWindows() ? PreventInstructionsFolderMove(path, stamp) : HoldPlanFolder(path, stamp);
        _pins.Add(new(path, stamp, handle));
    }

    private static bool Exists(string path)
    {
        try { File.GetAttributes(path); return true; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    internal void Verify()
    {
        foreach (var pin in _pins)
            if (Stamp(pin.Path, directory: true) != pin.Stamp) throw new IOException(Changed);
        if (Current.Path != _folder)
        {
            if (Exists(_folder)) throw new IOException(Changed);
        }
        else if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(Current.Handle) & (UnixFileMode)0xfff) !=
                 (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute))
            throw new UnauthorizedAccessException("Use an owner-only models directory with permission 0700.");
    }

    internal string Target(string digest, long bytes) =>
        Path.Join(_folder, FormattableString.Invariant($"model-{digest}-{bytes}.gguf"));

    internal IReadOnlyList<(string Path, long Size)> Candidates(CancellationToken token)
    {
        Verify();
        var rows = new List<(string, long)>();
        if (Current.Path == _folder)
        {
            int scanned = 0;
            foreach (var path in Directory.EnumerateFileSystemEntries(_folder))
            {
                token.ThrowIfCancellationRequested();
                if (++scanned > 512) throw new IOException("Too many entries in the profile’s models directory.");
                string name = Path.GetFileName(path);
                if (name.Length is < 77 or > 89 || !name.StartsWith("model-", StringComparison.Ordinal) ||
                    name[70] != '-' || !name.EndsWith(".gguf", StringComparison.Ordinal) ||
                    !name[6..70].All(char.IsAsciiHexDigitLower) ||
                    !long.TryParse(name.AsSpan(71..^5), NumberStyles.None, CultureInfo.InvariantCulture, out long size) ||
                    size is <= 0 or > GgufReader.MaxFileBytes || path != Target(name[6..70], size))
                    continue;
                if (rows.Count >= ModelLimit) throw new IOException("There are more than 64 managed GGUF files.");
                rows.Add((path, size));
            }
        }
        Verify();
        return rows;
    }

    internal void CheckVacant(string target, CancellationToken token)
    {
        if (Candidates(token).Count >= ModelLimit)
            throw new IOException("The profile already contains 64 managed GGUF files.");
        if (Exists(target)) throw new IOException("Refusing to overwrite an existing model.");
    }

    internal StagedModel Publish(string target, string model, LocalFile source, string digest,
        Action<long> copying, Action<long> verifying, Action authorize, CancellationToken token)
    {
        Verify();
        if (Current.Path != _folder)
        {
            token.ThrowIfCancellationRequested();
            CreatePlanFolder(Current.Handle, _folder);
            Hold(_folder);
            Verify();
        }
        string temporary = ".import-" + Guid.NewGuid().ToString("N") + ".part";
        string path = Path.Join(_folder, temporary);
        using var output = OperatingSystem.IsWindows()
            ? new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Delete)
            : new FileStream(NewWorktreeFile(Current.Handle, path, executable: false), FileAccess.Write);
        bool published = false;
        try
        {
            Verify();
            CheckPlanHandle(output.SafeFileHandle, Stamp(path));
            if (source.ReadDigest(token, output, copying) != digest)
                throw new IOException("The staged weights do not match the reviewed model.");
            output.Flush(flushToDisk: true);
            var expected = LocalFiles.Inspect(output.SafeFileHandle);
            if (expected.Length != source.Length || !ModelStore.Private(expected)) throw new IOException(Changed);
            Verify();
            // The Unix handle was opened write-only. Read back through a separately checked, non-following handle.
            using var read = OperatingSystem.IsWindows() ? null : LocalFiles.Acquire(path, executable: false);
            var handle = read ?? output.SafeFileHandle;
            if (LocalFiles.Inspect(handle) != expected ||
                LocalFiles.Digest(handle, source.Length, token, check: verifying) != digest)
                throw new IOException("The private copy failed its integrity check.");
            CheckVacant(target, token);
            authorize();
            Verify();
            CheckPlanHandle(output.SafeFileHandle, Stamp(path));
            if (LocalFiles.Inspect(output.SafeFileHandle) != expected) throw new IOException(Changed);
            token.ThrowIfCancellationRequested();
            // This no-replace rename is the commit point. A transfer in progress never has a discoverable GGUF name.
            if (OperatingSystem.IsWindows()) File.Move(path, target, overwrite: false);
            else PublishWorktreeFolder(Current.Handle, temporary, Path.GetFileName(target));
            published = true;
            Verify();
            CheckPlanHandle(output.SafeFileHandle, Stamp(target));
            return new(model, target, source.Length, expected.LastWriteTimeUtc);
        }
        finally
        {
            if (!published)
            {
                try
                {
                    if (OperatingSystem.IsLinux())
                        path = $"/proc/self/fd/{Current.Handle.DangerousGetHandle()}/{temporary}";
                    else Verify();
                    CheckPlanHandle(output.SafeFileHandle, Stamp(path));
                    File.Delete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    public void Dispose()
    {
        foreach (var pin in _pins) pin.Handle.Dispose();
    }
}
