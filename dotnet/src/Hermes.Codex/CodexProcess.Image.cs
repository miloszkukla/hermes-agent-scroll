using System.Buffers.Binary;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using Hermes.LocalModels;
using Microsoft.Win32.SafeHandles;

namespace Hermes.Codex;

internal sealed partial class CodexProcess
{
    private const string Bubblewrap = "/usr/bin/bwrap";

    private sealed class Image : IDisposable
    {
        private readonly SafeFileHandle _file;
        private readonly LocalFiles.Identity _id;
        internal string PathName { get; }
        internal string Digest { get; }

        internal Image(string path, CancellationToken token)
        {
            PathName = LocalFiles.ValidatePath(path, executable: true);
            _file = LocalFiles.Acquire(PathName, executable: true);
            try
            {
                _id = LocalFiles.Inspect(_file);
                if (_id.Length > 512L * 1024 * 1024 ||
                    !LocalFiles.OwnedUnix(_file, Linux.User()) && !LocalFiles.OwnedUnix(_file, 0) || !IsStatic())
                    throw new InvalidDataException("Choose a trusted, regular, static Linux Codex executable of at most 512 MiB.");
                Digest = LocalFiles.Digest(_file, _id.Length, token);
                Check();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private bool IsStatic()
        {
            var bytes = new byte[64];
            if (LocalFiles.ReadAt(_file, bytes, 64, 0) != 64 || !LocalFiles.ElfHeader(bytes)) return false;
            int machine = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 183 : 62;
            int count = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(56));
            long offset = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(32));
            if (BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(18)) != machine ||
                BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(54)) != 56 ||
                count is < 1 or > 256 || offset < 64 || offset > _id.Length - count * 56L) return false;
            bool code = false;
            for (int i = 0; i < count; i++)
            {
                if (LocalFiles.ReadAt(_file, bytes, 56, offset + i * 56L) != 56) return false;
                int type = BinaryPrimitives.ReadInt32LittleEndian(bytes);
                if (type == 3) return false; // PT_INTERP would require a loader and libraries from the host.
                if (type == 1 && (bytes[4] & 1) != 0) code = true;
            }
            return code;
        }

        internal void Check()
        {
            using var current = LocalFiles.Acquire(PathName, executable: true);
            if (LocalFiles.Inspect(current) != _id || LocalFiles.Inspect(_file) != _id)
                throw new IOException("The selected Codex executable changed. Review it again.");
        }

        internal FileStream Freeze(CancellationToken token)
        {
            Check();
            var stream = NewMemoryFile();
            try
            {
                var actual = LocalFiles.Digest(_file, _id.Length, token, stream);
                Seal(stream);
                if (actual != Digest || stream.Length != _id.Length)
                    throw new IOException("The Codex image differs from the reviewed executable.");
                Check();
                return stream;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        public void Dispose() => _file.Dispose();
    }

    private static FileStream NewMemoryFile()
    {
        const uint closeOnExec = 1, allowSealing = 2;
        return new FileStream(Linux.Descriptor(Linux.Memfd("hermes-image", closeOnExec | allowSealing)),
            FileAccess.ReadWrite);
    }

    private static void Seal(FileStream data)
    {
        const int addSeals = 1033, immutable = 1 | 2 | 4 | 8;
        data.Flush();
        data.Position = 0;
        if (Linux.Fcntl(Linux.Number(data.SafeFileHandle), addSeals, immutable) != 0)
            throw new IOException("Unable to pin the reviewed Codex image.");
    }

    private static void RequireSandbox()
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64) ||
            Linux.User() == 0)
            throw new PlatformNotSupportedException("Isolated Codex requires a non-root Linux x64 or arm64 user.");
        using var root = Linux.Open(Linux.CurrentDirectory, "/", Linux.Directory);
        using var usr = Linux.OpenDirectory(root, "usr");
        using var bin = Linux.OpenDirectory(usr, "bin");
        using var program = LocalFiles.Acquire(Bubblewrap, executable: true);
        foreach (var handle in new[] { root, usr, bin, program })
        {
            var id = Linux.Inspect(handle)!.Value.Id;
            if (id.Owner != 0 || (id.Mode & 0x12) != 0) throw new IOException("A trusted system bubblewrap is required.");
        }
        using var self = Linux.Descriptor(Linux.PidFd(Environment.ProcessId, 0));
        if (Linux.Signal(self, 0, IntPtr.Zero, 0) != 0) throw new IOException("Isolated process supervision is unavailable.");
    }

    private static void CheckSystemFile(SafeFileHandle file, string path)
    {
        var current = Linux.Open(Linux.CurrentDirectory, "/", Linux.Directory);
        try
        {
            var parts = path[1..].Split('/');
            uint expected = 0;
            for (int i = 0; i < parts.Length - 1; i++)
            {
                var next = Linux.OpenDirectory(current, parts[i]);
                current.Dispose();
                current = next;
                var id = Linux.Inspect(current)!.Value.Id;
                // systemd-resolved owns its runtime directory on many distributions.
                if (i == 2 && path.StartsWith("/run/systemd/resolve/", StringComparison.Ordinal))
                {
                    if (id.Owner == Linux.User()) throw StateChanged();
                    expected = id.Owner;
                }
                if (id.Owner != expected || (id.Mode & 0x12) != 0) throw StateChanged();
            }
            var stamp = Linux.Inspect(file)!.Value;
            if (stamp != Linux.Inspect(current, parts[^1]) || (stamp.Id.Mode & 0x12) != 0 ||
                stamp.Id.Owner != expected && stamp.Id.Owner != 0) throw StateChanged();
        }
        finally { current.Dispose(); }
    }

    private static SafeFileHandle Authorities()
    {
        const string path = "/etc/ssl/certs/ca-certificates.crt";
        var file = LocalFiles.Acquire(path, executable: false);
        try
        {
            CheckSystemFile(file, path);
            var id = LocalFiles.Inspect(file);
            if (!LocalFiles.OwnedUnix(file, 0) || (id.Mode & 0x12) != 0 || id.Length > 8 * 1024 * 1024)
                throw new IOException("A trusted system CA bundle is required.");
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    // Export nameserver addresses only. Local search domains, host aliases, account
    // details, proxy settings and the rest of /etc are not part of the child image.
    private static FileStream Resolver()
    {
        const string config = "/etc/resolv.conf";
        var path = new FileInfo(config).LinkTarget is { } link ? Path.GetFullPath(link, "/etc") : config;
        if (path is not (config or "/run/systemd/resolve/stub-resolv.conf" or "/run/systemd/resolve/resolv.conf" or
            "/run/NetworkManager/resolv.conf" or "/run/resolvconf/resolv.conf")) throw StateChanged();
        using var file = LocalFiles.Acquire(path, executable: false);
        CheckSystemFile(file, path);
        var id = LocalFiles.Inspect(file);
        if (id.Length > 65536 || (id.Mode & 0x12) != 0 ||
            !LocalFiles.OwnedUnix(file, 0) && !path.StartsWith("/run/systemd/resolve/", StringComparison.Ordinal))
            throw StateChanged();
        var bytes = new byte[id.Length];
        if (LocalFiles.ReadAt(file, bytes, bytes.Length, 0) != bytes.Length) throw StateChanged();
        var result = new StringBuilder();
        foreach (var line in Encoding.ASCII.GetString(bytes).Split('\n'))
        {
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && parts[0] == "nameserver" && IPAddress.TryParse(parts[1], out var address))
                result.Append("nameserver ").Append(address).Append('\n');
        }
        if (result.Length == 0) throw new IOException("No usable system name server is available.");
        var copy = NewMemoryFile();
        try
        {
            copy.Write(Encoding.ASCII.GetBytes(result.ToString()));
            Seal(copy);
            return copy;
        }
        catch
        {
            copy.Dispose();
            throw;
        }
    }
}
