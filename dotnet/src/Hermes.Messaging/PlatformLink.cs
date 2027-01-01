using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using Hermes.Core;

namespace Hermes.Messaging;

/// <summary>
/// A private, temporary link to the current messaging owner. The profile marker
/// authorizes requests. Only this process holds the signing key for responses.
/// No message, address, transport exception or user identifier is sent.
/// </summary>
internal sealed class PlatformLink : IDisposable
{
    private const PipeOptions Options = PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous;
    private const int MarkerSize = 128, SlotSize = 13, RequestSize = 74, SignatureSize = 64;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(3);
    private static readonly ConcurrentDictionary<string, PlatformLink> Local = new();

    private readonly CancellationTokenSource _stop = new();
    private readonly ProfileFileLock _lease;
    private readonly string _file;
    private readonly byte[] _marker = new byte[MarkerSize];
    private readonly ECDsa _signer;
    private readonly string _owner;
    private readonly Func<string, string?, bool, long, PlatformSnapshot?> _query;
    private readonly NamedPipeServerStream _server;
    private readonly Lock _shutdown = new();
    private bool _closed;
    internal Task Completion { get; }

    private static byte[] Scope(string database)
    {
        string path = ProfileFileLock.PhysicalPath(Path.GetFullPath(database));
        return SHA256.HashData(Encoding.UTF8.GetBytes("Hermes.Platforms/1\n" + path));
    }

    private static string Pipe(string owner) => (OperatingSystem.IsWindows() ? "" : "/tmp/") + "hermes-platforms-" + owner;
    private static string Owner(byte[] marker) => Convert.ToHexStringLower(SHA256.HashData(marker));

    private static ProfileFileLock Claim(string path)
    {
        try { return ProfileFileLock.Open(path, create: true, exclusive: true); }
        catch (IOException) { return ProfileFileLock.Open(path, create: false, exclusive: true); }
    }

    internal static PlatformLink Start(string database, Func<string, string?, bool, long, PlatformSnapshot?> query)
    {
        var lease = Claim(database + ".platforms.lock");
        try { return new(database, lease, query); }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private PlatformLink(string database, ProfileFileLock lease, Func<string, string?, bool, long, PlatformSnapshot?> query)
    {
        _lease = lease;
        _query = query;
        _file = database + ".platforms";
        _signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        try
        {
            Scope(database).CopyTo(_marker, 0);
            RandomNumberGenerator.Fill(_marker.AsSpan(32, 32));
            var point = _signer.ExportParameters(false).Q;
            point.X!.CopyTo(_marker, 64);
            point.Y!.CopyTo(_marker, 96);
            _owner = Owner(_marker);
            _server = new NamedPipeServerStream(Pipe(_owner), PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                Options | PipeOptions.FirstPipeInstance, 4096, 4096);
            try
            {
                string staged = _file + "." + Guid.NewGuid().ToString("N");
                try
                {
                    using (var file = ProfileFileLock.Open(staged, create: true, exclusive: true))
                    {
                        RandomAccess.Write(file.Handle, _marker, 0);
                        RandomAccess.FlushToDisk(file.Handle);
                    }
                    File.Move(staged, _file, overwrite: true);
                }
                finally { File.Delete(staged); }
                if (!Local.TryAdd(_owner, this)) throw new IOException();
                Completion = Task.Run(ServeAsync);
            }
            catch
            {
                _server.Dispose();
                throw;
            }
        }
        catch
        {
            _signer.Dispose();
            _stop.Dispose();
            throw;
        }
    }

    private static byte[] Marker(string path)
    {
        using var file = ProfileFileLock.Open(path, create: false, exclusive: false);
        if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(file.Handle) &
            ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0) throw new IOException();
        var marker = new byte[MarkerSize];
        if (RandomAccess.GetLength(file.Handle) != MarkerSize || RandomAccess.Read(file.Handle, marker, 0) != MarkerSize)
            throw new IOException();
        return marker;
    }

    private static bool Active(string path)
    {
        string lease = path + ".lock";
        try
        {
            if ((File.GetAttributes(lease) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            if (File.Exists(path)) throw new IOException();
            return false;
        }
        // A killed owner can leave a stale marker, but never a kernel lease.
        // Lock contention alone does not establish identity. The reply must
        // also match this profile, fresh challenge, request and owner key.
        try
        {
            using var idle = ProfileFileLock.Open(lease, create: false, exclusive: true);
            return false;
        }
        catch (IOException) { return true; }
    }

    internal static PlatformSnapshot? Read(string database, PlatformStatus? reviewed, bool pause,
        CancellationToken token, bool forcePipe = false)
    {
        string path = database + ".platforms";
        if (!Active(path)) return null;
        byte[] marker = Marker(path);
        try
        {
            if (!Scope(database).AsSpan().SequenceEqual(marker.AsSpan(0, 32))) throw new IOException();
            string owner = Owner(marker);
            if (reviewed != null && reviewed.Owner != owner) throw new IOException();
            token.ThrowIfCancellationRequested();
            PlatformSnapshot? result;
            if (!forcePipe && Local.TryGetValue(owner, out var link))
                result = link._query(owner, reviewed?.Name, pause, reviewed?.Revision ?? 0);
            else
                result = ExchangeAsync(marker, owner, reviewed, pause, token).GetAwaiter().GetResult();
            token.ThrowIfCancellationRequested();
            if (result == null || !Active(path) || !Current(path, marker)) throw new IOException();
            return result;
        }
        finally { CryptographicOperations.ZeroMemory(marker); }
    }

    private static bool Current(string path, byte[] marker)
    {
        var loaded = Marker(path);
        try { return CryptographicOperations.FixedTimeEquals(loaded, marker); }
        finally { CryptographicOperations.ZeroMemory(loaded); }
    }

    private async Task ServeAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await _server.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                limit.CancelAfter(Limit);
                try { await ServeOneAsync(limit.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { }
                finally
                {
                    // A client may close while a frame is being read. The pipe
                    // then reports Broken and still requires an explicit reset.
                    _server.Disconnect();
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        finally
        {
            Close();
            _server.Dispose();
            _signer.Dispose();
            CryptographicOperations.ZeroMemory(_marker);
            _stop.Dispose();
        }
    }

    private async Task ServeOneAsync(CancellationToken token)
    {
        var challenge = RandomNumberGenerator.GetBytes(32);
        await _server.WriteAsync(challenge, token).ConfigureAwait(false);
        var request = new byte[RequestSize];
        await _server.ReadExactlyAsync(request, token).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(request.AsSpan(42), Mac(_marker, challenge, request)))
            return;
        byte action = request[0], index = request[1];
        long revision = BinaryPrimitives.ReadInt64LittleEndian(request.AsSpan(2));
        if (action > 2 || index >= PlatformControls.Names.Length ||
            (action == 0 ? index != 0 || revision != 0 : revision <= 0)) return;
        token.ThrowIfCancellationRequested();
        if (!Active(_file) || !Current(_file, _marker)) return;
        var snapshot = _query(_owner, action == 0 ? null : PlatformControls.Names[index], action == 1, revision);
        if (snapshot == null) return;
        var body = new byte[PlatformControls.Names.Length * SlotSize];
        foreach (var row in snapshot.Platforms)
        {
            int offset = Array.IndexOf(PlatformControls.Names, row.Name) * SlotSize;
            body[offset] = checked((byte)Array.IndexOf(PlatformRun.States, row.State));
            BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(offset + 1), row.Attempts);
            BinaryPrimitives.WriteInt64LittleEndian(body.AsSpan(offset + 5), row.Revision);
        }
        byte[] proof = [.. challenge, .. request, .. body];
        var signature = _signer.SignData(proof, HashAlgorithmName.SHA256);
        await _server.WriteAsync(body, token).ConfigureAwait(false);
        await _server.WriteAsync(signature, token).ConfigureAwait(false);
    }

    private static byte[] Mac(byte[] marker, byte[] challenge, byte[] request)
    {
        byte[] content = [.. challenge, .. request.AsSpan(0, 42)];
        return HMACSHA256.HashData(marker.AsSpan(32, 32), content);
    }

    private static async Task<PlatformSnapshot> ExchangeAsync(byte[] marker, string owner, PlatformStatus? reviewed,
        bool pause, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(Limit);
        using var pipe = new NamedPipeClientStream(".", Pipe(owner), PipeDirection.InOut, Options);
        await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
        var challenge = new byte[32];
        await pipe.ReadExactlyAsync(challenge, timeout.Token).ConfigureAwait(false);
        var request = new byte[RequestSize];
        if (reviewed != null)
        {
            request[0] = pause ? (byte)1 : (byte)2;
            request[1] = checked((byte)Array.IndexOf(PlatformControls.Names, reviewed.Name));
            BinaryPrimitives.WriteInt64LittleEndian(request.AsSpan(2), reviewed.Revision);
        }
        RandomNumberGenerator.Fill(request.AsSpan(10, 32));
        Mac(marker, challenge, request).CopyTo(request, 42);
        await pipe.WriteAsync(request, timeout.Token).ConfigureAwait(false);
        var body = new byte[PlatformControls.Names.Length * SlotSize];
        var signature = new byte[SignatureSize];
        await pipe.ReadExactlyAsync(body, timeout.Token).ConfigureAwait(false);
        await pipe.ReadExactlyAsync(signature, timeout.Token).ConfigureAwait(false);
        using var verifier = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = marker[64..96], Y = marker[96..] }
        });
        byte[] proof = [.. challenge, .. request, .. body];
        if (!verifier.VerifyData(proof, signature, HashAlgorithmName.SHA256)) throw new IOException();
        return Decode(owner, body, reviewed, pause);
    }

    internal static PlatformSnapshot Decode(string owner, ReadOnlySpan<byte> body, PlatformStatus? reviewed, bool pause)
    {
        if (body.Length != PlatformControls.Names.Length * SlotSize) throw new IOException();
        var rows = new List<PlatformStatus>();
        for (int i = 0; i < PlatformControls.Names.Length; i++)
        {
            var slot = body.Slice(i * SlotSize, SlotSize);
            if (slot[0] == 0 && slot.IndexOfAnyExcept((byte)0) < 0) continue;
            int attempts = BinaryPrimitives.ReadInt32LittleEndian(slot[1..]);
            long revision = BinaryPrimitives.ReadInt64LittleEndian(slot[5..]);
            if (slot[0] == 0 || slot[0] >= PlatformRun.States.Length || attempts is < 0 or > 1_000_000 ||
                revision <= 0 || slot[0] == 2 && attempts != 0) throw new IOException();
            rows.Add(new(owner, PlatformControls.Names[i], PlatformRun.States[slot[0]], attempts, revision));
        }
        if (rows.Count == 0 || reviewed != null && !rows.Any(row => row.Name == reviewed.Name &&
            row.Revision == checked(reviewed.Revision + 1) && row.State == (pause ? "paused" : "retrying") &&
            row.Attempts == (pause ? reviewed.Attempts : 0))) throw new IOException();
        return new(true, rows);
    }

    public void Dispose() => Close();

    private void Close()
    {
        lock (_shutdown)
        {
            if (_closed) return;
            _closed = true;
            Local.TryRemove(_owner, out _);
            try { if (Current(_file, _marker)) File.Delete(_file); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
            finally
            {
                _lease.Dispose();
                _stop.Cancel();
            }
        }
    }
}
