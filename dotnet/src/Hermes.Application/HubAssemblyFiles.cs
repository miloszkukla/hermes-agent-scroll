using System.Runtime.InteropServices;
using Hermes.LocalModels;
using Microsoft.Win32.SafeHandles;

namespace Hermes.Application;

internal sealed partial class ModelFolder
{
    internal void VerifyHubFolder(string home)
    {
        if (_folder != Path.Join(home, "models") || _pins.Any(pin => pin.Handle.IsClosed || pin.Handle.IsInvalid))
            throw new IOException(Changed);
        Verify();
    }

    /// <summary>Allocate on the same pinned filesystem as publication, never under a repository-supplied name.</summary>
    internal SafeFileHandle OpenHubTemporary()
    {
        Verify();
        LocalFiles.RequireOwner(Current.Handle, Current.Path);
        SafeFileHandle handle;
        if (OperatingSystem.IsLinux())
        {
            // O_TMPFILE | O_EXCL prevents linking the inode. Open with mode 000 so even a new open
            // through /proc/self/fd cannot acquire read or write access from our descriptor.
            const int temporary = 0x400000, exclusive = 0x80, closeOnExec = 0x80000, readWrite = 2;
            var (directory, noFollow) = LocalFiles.LinuxFlags(RuntimeInformation.ProcessArchitecture);
            int fd = OpenPartAt(Current.Handle, ".", temporary | directory | exclusive | closeOnExec | noFollow | readWrite, 0);
            if (fd < 0)
                throw new IOException("Cannot allocate an anonymous model part. Use a local filesystem supporting O_TMPFILE.");
            handle = new SafeFileHandle(fd, ownsHandle: true);
        }
        else if (OperatingSystem.IsWindows())
        {
            // Directory pins deny moves. CREATE_NEW and exclusive sharing keep this delete-on-close
            // entry private until the last handle closes, even if the operation crashes.
            string path = Path.Join(Current.Path, ".hub-" + Guid.NewGuid().ToString("N") + ".tmp");
            handle = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                FileOptions.DeleteOnClose | FileOptions.RandomAccess);
        }
        else throw new PlatformNotSupportedException("Private split downloads are unavailable on this system.");
        try
        {
            LocalFiles.RequireOwner(handle);
            if (RandomAccess.GetLength(handle) != 0 ||
                OperatingSystem.IsLinux() && LocalFiles.InspectAnonymous(handle).Device != Current.Stamp.Device)
                throw new IOException(Changed);
            Verify();
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    [DllImport("libc", EntryPoint = "openat")]
    private static extern int OpenPartAt(SafeFileHandle folder, string path, int flags, uint mode);
}

internal sealed partial class ModelStore
{
    private sealed class HubParts : IDisposable
    {
        private readonly List<SafeFileHandle> _parts = [];
        private readonly List<LocalFiles.Identity> _stamps = [];
        private readonly List<Stream> _views = [];
        internal IReadOnlyList<Stream> Views => _views;

        internal void Allocate(ModelFolder folder) => _parts.Add(folder.OpenHubTemporary());

        internal HubPartWriter Writer(int index, long length, Action check) => new(_parts[index], length, check);

        private static LocalFiles.Identity Inspect(SafeFileHandle handle)
        {
            LocalFiles.RequireOwner(handle);
            return OperatingSystem.IsLinux() ? LocalFiles.InspectAnonymous(handle) : LocalFiles.Inspect(handle);
        }

        internal void Complete(int index, long length)
        {
            var handle = _parts[index];
            RandomAccess.FlushToDisk(handle);
            var stamp = Inspect(handle);
            if (stamp.Length != length || _stamps.Any(other => other.Device == stamp.Device &&
                other.FileId == stamp.FileId && other.FileIdHigh == stamp.FileIdHigh))
                throw new IOException("A temporary GGUF part changed.");
            _stamps.Add(stamp);
            _views.Add(LocalFile.OpenData(handle, length));
        }

        internal void Check()
        {
            for (int i = 0; i < _stamps.Count; i++)
                if (Inspect(_parts[i]) != _stamps[i]) throw new IOException("A temporary GGUF part changed.");
        }

        internal void Verify(HubBuild build, IProgress<long> progress, CancellationToken token)
        {
            Check();
            long done = 0;
            for (int i = 0; i < _parts.Count; i++)
            {
                var member = build.Members[i];
                string digest = LocalFiles.Digest(_parts[i], member.Bytes, token, check: offset => progress.Report(done + offset));
                if (digest != member.Sha256) throw new InvalidDataException("A downloaded GGUF part failed its SHA-256 check.");
                done += member.Bytes;
                progress.Report(done);
            }
            Check();
        }

        public void Dispose()
        {
            foreach (var view in _views) view.Dispose();
            foreach (var handle in _parts) handle.Dispose();
        }
    }

    // The transport can only append the remaining reviewed bytes during CopyAsync. It cannot
    // read the part, reach the underlying handle, truncate it, or reuse the sink after download.
    private sealed class HubPartWriter(SafeFileHandle handle, long limit, Action check) : Stream
    {
        private readonly Lock _gate = new();
        private long _position;
        private bool _closed;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => !_closed;
        public override long Length => _position;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer) => Append(buffer, CancellationToken.None);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Append(buffer.AsSpan(offset, count), cancellationToken);
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Append(buffer.Span, cancellationToken);
            return ValueTask.CompletedTask;
        }

        private void Append(ReadOnlySpan<byte> buffer, CancellationToken token)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_closed, this);
                if (buffer.Length > limit - _position)
                {
                    _closed = true;
                    throw new InvalidDataException("A GGUF part exceeded its reviewed size.");
                }
                while (!buffer.IsEmpty)
                {
                    token.ThrowIfCancellationRequested();
                    check();
                    var length = OperatingSystem.IsLinux() ? LocalFiles.InspectAnonymous(handle).Length : RandomAccess.GetLength(handle);
                    if (length != _position) throw new IOException("A temporary GGUF part changed.");
                    int chunk = Math.Min(64 * 1024, buffer.Length);
                    RandomAccess.Write(handle, buffer[..chunk], _position);
                    _position += chunk;
                    buffer = buffer[chunk..];
                }
            }
        }

        internal void Seal()
        {
            lock (_gate)
            {
                if (_closed || _position != limit) throw new InvalidDataException("A downloaded GGUF part was incomplete.");
                _closed = true;
            }
        }

        protected override void Dispose(bool disposing)
        {
            lock (_gate) _closed = true;
            base.Dispose(disposing);
        }
    }
}
