using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using FileStamp = Hermes.Tools.FileAccessPolicy.FileStamp;
using static Hermes.Tools.GitSource;

namespace Hermes.Tools;

/// <summary>Keep reviewed paths bound to their filesystem identities and exact small routing files.</summary>
internal sealed class WorktreePins(CancellationToken token) : IDisposable
{
    private sealed record Held(string Path, FileStamp Identity, SafeFileHandle Handle, byte[]? Content, long Birth, uint Nanos);
    private readonly Dictionary<string, Held> _held = new(StringComparer.Ordinal);
    private readonly HashSet<string> _absent = new(StringComparer.Ordinal);
    private int _remaining = 16 * 1024 * 1024;
    private ulong? _volume;

    internal string Fingerprint => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
    {
        held = _held.Values.OrderBy(x => x.Path, StringComparer.Ordinal).Select(x => new
        {
            x.Path, x.Identity, x.Birth, x.Nanos, digest = x.Content == null ? null : SHA256.HashData(x.Content)
        }),
        absent = _absent.Order(StringComparer.Ordinal)
    })));

    internal FileStamp BindRoot(string path)
    {
        Require(TryBindRoot(path, out var root));
        return root;
    }

    internal bool TryBindRoot(string path, out FileStamp root)
    {
        root = default;
        if (OperatingSystem.IsWindows()) Require(new DriveInfo(path).DriveType == DriveType.Fixed);
        // Stop at the first missing or linked component. Never probe a leaf below a redirect.
        var chain = new Stack<string>();
        for (string? current = path; current != null; current = Path.GetDirectoryName(current))
            chain.Push(current);
        foreach (var component in chain)
        {
            token.ThrowIfCancellationRequested();
            if (!LibraryIdentity.Exists(component))
            {
                Absent(component);
                return false;
            }
            root = Bind(component);
        }
        _volume ??= root.Device;
        Require(root.Device == _volume);
        return true;
    }

    internal FileStamp Bind(string path)
    {
        token.ThrowIfCancellationRequested();
        if (_held.TryGetValue(path, out var existing))
        {
            Require(existing.Content == null);
            return existing.Identity;
        }
        Require(!_absent.Contains(path) && _held.Count < 1024);
        FileAccessPolicy.RejectLinkedAncestors(path);
        var stamp = FileAccessPolicy.Stamp(path, directory: true);
        var (birth, nanos) = FileAccessPolicy.DirectoryBirth(path);
        _held.Add(path, new(path, stamp, FileAccessPolicy.HoldPlanFolder(path, stamp), null, birth, nanos));
        return stamp;
    }

    internal byte[]? File(string path, int limit, bool optional = false)
    {
        token.ThrowIfCancellationRequested();
        if (_held.TryGetValue(path, out var existing))
        {
            Require(existing.Content != null && existing.Content.Length <= limit);
            return existing.Content;
        }
        Require(_held.Count < 1024);
        FileAccessPolicy.RejectLinkedAncestors(path);
        if (!LibraryIdentity.Exists(path))
        {
            Require(optional);
            _absent.Add(path);
            return null;
        }
        Require(!_absent.Contains(path));
        var stamp = FileAccessPolicy.Stamp(path);
        Require(stamp.Device == _volume);
        var handle = FileAccessPolicy.PinGitPointer(path, stamp);
        try
        {
            var bytes = FileAccessPolicy.ReadPinned(path, handle, stamp, Math.Min(_remaining, limit));
            _remaining -= bytes.Length;
            _held.Add(path, new(path, stamp, handle, bytes, System.IO.File.GetCreationTimeUtc(path).Ticks, 0));
            return bytes;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal void Absent(string path)
    {
        token.ThrowIfCancellationRequested();
        FileAccessPolicy.RejectLinkedAncestors(path);
        Require(!LibraryIdentity.Exists(path) && !_held.ContainsKey(path));
        _absent.Add(path);
    }

    internal bool ExpectedAbsent(string path) => _absent.Contains(path);

    internal void Created(string path)
    {
        Require(_absent.Remove(path));
        Bind(path);
    }

    internal void Verify()
    {
        foreach (var item in _held.Values)
        {
            token.ThrowIfCancellationRequested();
            FileAccessPolicy.RejectLinkedAncestors(item.Path);
            FileAccessPolicy.CheckPlanHandle(item.Handle, item.Identity, directory: item.Content == null);
            if (item.Content == null)
                Require(FileAccessPolicy.Stamp(item.Path, directory: true) == item.Identity);
            else
                Require(FileAccessPolicy.ReadPinned(item.Path, item.Handle, item.Identity, item.Content.Length)
                    .AsSpan().SequenceEqual(item.Content));
        }
        foreach (string path in _absent)
        {
            token.ThrowIfCancellationRequested();
            FileAccessPolicy.RejectLinkedAncestors(path);
            Require(!LibraryIdentity.Exists(path));
        }
    }

    public void Dispose()
    {
        foreach (var item in _held.Values) item.Handle.Dispose();
        _held.Clear();
    }
}
