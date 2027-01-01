using System.Diagnostics;

namespace Hermes.Gateway;

/// <summary>One OpenSSH direct-tcpip channel, owned by a single WebSocket upgrade.</summary>
internal sealed class SshTunnel : Stream
{
    readonly Process _child;
    readonly Stream _read;
    readonly Stream _write;
    readonly Task _errors;
    readonly Lock _gate = new();
    Task? _closed;

    internal SshTunnel(SshGateway ssh, Uri endpoint)
    {
        var host = endpoint.Host switch
        {
            "127.0.0.1" or "localhost" => "127.0.0.1",
            "[::1]" => "[::1]",
            _ => throw new InvalidDataException("Remote Hermes must use a loopback endpoint.")
        };
        _child = ssh.Launch(null, FormattableString.Invariant($"{host}:{endpoint.Port}"));
        _read = _child.StandardOutput.BaseStream;
        _write = _child.StandardInput.BaseStream;
        _errors = _child.StandardError.BaseStream.CopyToAsync(Stream.Null);
    }

    public override bool CanRead => _read.CanRead;
    public override bool CanWrite => _write.CanWrite;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Flush() => _write.Flush();
    public override Task FlushAsync(CancellationToken token) => _write.FlushAsync(token);
    public override int Read(byte[] buffer, int offset, int count) => _read.Read(buffer, offset, count);
    public override void Write(byte[] buffer, int offset, int count) => _write.Write(buffer, offset, count);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
        _read.ReadAsync(buffer, offset, count, token);
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
        _write.WriteAsync(buffer, offset, count, token);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
        _read.ReadAsync(buffer, token);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) =>
        _write.WriteAsync(buffer, token);

    Task CloseTunnel()
    {
        lock (_gate) return _closed ??= StopAsync();
    }

    async Task StopAsync()
    {
        try { await SshGateway.ReapAsync(_child, _errors).ConfigureAwait(false); }
        finally { _child.Dispose(); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _ = CloseTunnel();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await CloseTunnel().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }
}
