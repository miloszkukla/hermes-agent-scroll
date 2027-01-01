using System.Buffers.Binary;
using System.Buffers.Text;
using System.IO.Pipes;
using System.Security.Cryptography;
using Hermes.Core;
using Hermes.Storage;
using Hermes.Tools;

namespace Hermes.Application;

internal sealed partial class LivePipe
{
    // Path, directory and database are independent checks. Restoring a byte-identical copy,
    // moving the original into a new profile directory, or changing the session invalidates it.
    internal sealed class Scope
    {
        private readonly Profile _profile;
        private readonly SessionStore _store;
        private readonly LiveBoundary _session;
        private readonly string _home;
        private readonly FileAccessPolicy.FileStamp _folder;
        internal byte[] Binding { get; }

        internal Scope(Profile profile, SessionStore store, string id)
        {
            if (!AesGcm.IsSupported || !Guid.TryParseExact(id, "N", out _) ||
                profile.Home.StartsWith(@"\\", StringComparison.Ordinal)) throw Unavailable();
            _profile = profile;
            _store = store;
            _home = ProfileFileLock.PhysicalPath(profile.Home);
            _folder = Folder();
            var database = store.LiveDatabase(profile.SessionsPath, profile.Name);
            _session = store.ReadLiveBoundary(id);
            if (_session.Automatic) throw Unavailable();
            Binding = SHA256.HashData(Utf8.GetBytes(FormattableString.Invariant(
                $"hermes-live/v1\0{_home}\0{profile.Name}\0{_folder.Device}:{_folder.Number}\0{database.Device}:{database.FileId}\0{id}\0{_session.CreatedAt.Ticks}")));
        }

        private FileAccessPolicy.FileStamp Folder()
        {
            if (ProfileFileLock.PhysicalPath(_profile.Home) != _home) throw Unavailable();
            FileAccessPolicy.RejectLinkedAncestors(_home);
            return FileAccessPolicy.Stamp(_home, directory: true);
        }

        // Unix socket paths include the full temporary directory. Keep the 128-bit name compact.
        internal string Name(byte[] key) => "hl-" + Base64Url.EncodeToString(HMACSHA256.HashData(key, Binding).AsSpan(0, 16));

        internal long Check()
        {
            if (Folder() != _folder) throw Unavailable();
            var row = _store.ReadLiveBoundary(_session.SessionId);
            if (row.CreatedAt != _session.CreatedAt || row.Workspace != _session.Workspace ||
                row.Route != _session.Route || row.Model != _session.Model || row.Automatic) throw Unavailable();
            return row.LastSequence;
        }
    }

    private sealed class Wire(PipeStream pipe, AesGcm cipher) : IDisposable
    {
        private const int Header = 16, Tag = 16;
        private int _frames;
        private int _remaining = 64 * 1024 * 1024;

        // Both peers contribute fresh 256-bit challenges. HKDF partitions the per-connection
        // material into two different proofs and a separate one-way AES-GCM traffic key.
        internal static async Task<Wire> OpenAsync(PipeStream pipe, Scope scope, byte[] key, bool owner, CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(Timeout);
            var ct = timeout.Token;
            scope.Check();
            byte[] challenges = new byte[64];
            if (owner)
            {
                RandomNumberGenerator.Fill(challenges.AsSpan(0, 32));
                await pipe.WriteAsync(challenges.AsMemory(0, 32), ct).ConfigureAwait(false);
                await pipe.ReadExactlyAsync(challenges.AsMemory(32), ct).ConfigureAwait(false);
            }
            else
            {
                await pipe.ReadExactlyAsync(challenges.AsMemory(0, 32), ct).ConfigureAwait(false);
                RandomNumberGenerator.Fill(challenges.AsSpan(32));
                await pipe.WriteAsync(challenges.AsMemory(32), ct).ConfigureAwait(false);
            }

            var material = HKDF.DeriveKey(HashAlgorithmName.SHA256, key, 96, challenges, scope.Binding);
            try
            {
                if (owner) await pipe.WriteAsync(material.AsMemory(0, 32), ct).ConfigureAwait(false);
                byte[] peer = new byte[32];
                await pipe.ReadExactlyAsync(peer, ct).ConfigureAwait(false);
                if (!CryptographicOperations.FixedTimeEquals(material.AsSpan(owner ? 32 : 0, 32), peer))
                    throw Unavailable();
                scope.Check();
                if (!owner) await pipe.WriteAsync(material.AsMemory(32, 32), ct).ConfigureAwait(false);
                return new Wire(pipe, new AesGcm(material.AsSpan(64), Tag));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(material);
                CryptographicOperations.ZeroMemory(key);
            }
        }

        // Every frame, including heartbeats and the final close, consumes a unique sequential
        // nonce under this connection's key. Reordered, repeated or altered frames fail closed.
        private byte[] Next(int count)
        {
            if (count < Header || count > Header + MaxTextBytes || count > _remaining || ++_frames > 16_384)
                throw Unavailable();
            _remaining -= count;
            var nonce = new byte[12];
            BinaryPrimitives.WriteInt32BigEndian(nonce.AsSpan(8), _frames);
            return nonce;
        }

        internal async Task WriteAsync(LivePipeFrame frame, CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(Timeout);
            int count = Header + Utf8.GetByteCount(frame.Text);
            var nonce = Next(count);
            var packet = new byte[4 + count + Tag];
            var body = new byte[count];
            BinaryPrimitives.WriteInt32BigEndian(packet, count);
            BinaryPrimitives.WriteInt64BigEndian(body, frame.Revision);
            BinaryPrimitives.WriteInt64BigEndian(body.AsSpan(8), frame.BaseSequence);
            Utf8.GetBytes(frame.Text, body.AsSpan(Header));
            cipher.Encrypt(nonce, body, packet.AsSpan(4, count), packet.AsSpan(4 + count), packet.AsSpan(0, 4));
            await pipe.WriteAsync(packet, timeout.Token).ConfigureAwait(false);
        }

        internal async Task<LivePipeFrame> ReadAsync(CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(Timeout);
            var header = new byte[4];
            await pipe.ReadExactlyAsync(header, timeout.Token).ConfigureAwait(false);
            int count = BinaryPrimitives.ReadInt32BigEndian(header);
            var nonce = Next(count);
            var packet = new byte[count + Tag];
            await pipe.ReadExactlyAsync(packet, timeout.Token).ConfigureAwait(false);
            var body = new byte[count];
            cipher.Decrypt(nonce, packet.AsSpan(0, count), packet.AsSpan(count), body, header);
            return new(BinaryPrimitives.ReadInt64BigEndian(body), BinaryPrimitives.ReadInt64BigEndian(body.AsSpan(8)),
                Utf8.GetString(body, Header, count - Header));
        }

        public void Dispose() => cipher.Dispose();
    }
}
