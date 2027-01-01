using System.Buffers.Binary;
using System.Buffers.Text;
using System.IO.Pipes;
using System.Security.Cryptography;

namespace Hermes.Application.Tests;

public sealed partial class LivePipeTests
{
    private const PipeOptions PipeSettings = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
    private static byte[] Key(LivePipe pipe) =>
        Base64Url.DecodeFromChars(pipe.Invitation.AsSpan(LivePipe.InvitationPrefix.Length));

    [Fact]
    public async Task DiscoveryAndEchoingTheOwnerProofCannotAuthorizeAViewer()
    {
        using var owner = Start();
        var scope = new LivePipe.Scope(_profile, _reader, _id);
        string name = scope.Name(Key(owner));
        Assert.DoesNotContain(_id, name);
        Assert.DoesNotContain(owner.Invitation, name);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeSettings);
        await client.ConnectAsync(limit.Token);
        owner.Publish(_head, "must remain private");
        byte[] response = new byte[32];
        await client.ReadExactlyAsync(response, limit.Token);
        await client.WriteAsync(RandomNumberGenerator.GetBytes(32), limit.Token);
        await client.ReadExactlyAsync(response, limit.Token);
        await client.WriteAsync(response, limit.Token);
        await owner.Completion.WaitAsync(limit.Token);
        Assert.False(owner.Connected);
        Assert.True(owner.Closed);
        Assert.Equal(0, await client.ReadAsync(response, limit.Token));
    }

    [Theory]
    [InlineData("forged")]
    [InlineData("replay")]
    [InlineData("modified")]
    [InlineData("oversized")]
    public async Task AReplacedPipeCannotInjectOrReplayAFrame(string fault)
    {
        using var owner = Start();
        var scope = new LivePipe.Scope(_profile, _reader, _id);
        var key = Key(owner);
        string name = scope.Name(key);
        owner.Dispose();
        await owner.Completion.WaitAsync(TimeSpan.FromSeconds(5), Token);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = limit.Token;
        using var replacement = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeSettings | PipeOptions.FirstPipeInstance);
        var ready = replacement.WaitForConnectionAsync(ct);
        var viewer = Listen(owner);
        await ready;
        var nonces = RandomNumberGenerator.GetBytes(64);
        await replacement.WriteAsync(nonces.AsMemory(0, 32), ct);
        await replacement.ReadExactlyAsync(nonces.AsMemory(32), ct);
        var material = HKDF.DeriveKey(HashAlgorithmName.SHA256, key, 96, nonces, scope.Binding);
        if (fault == "forged") material[0] ^= 1;
        await replacement.WriteAsync(material.AsMemory(0, 32), ct);
        if (fault != "forged")
        {
            var proof = new byte[32];
            await replacement.ReadExactlyAsync(proof, ct);
            Assert.True(CryptographicOperations.FixedTimeEquals(proof, material.AsSpan(32, 32)));
            using var cipher = new AesGcm(material.AsSpan(64), 16);
            byte[] handshake = new byte[36], nonce = new byte[12];
            nonce[^1] = 1;
            BinaryPrimitives.WriteInt32BigEndian(handshake, 16);
            cipher.Encrypt(nonce, new byte[16], handshake.AsSpan(4, 16), handshake.AsSpan(20), handshake.AsSpan(0, 4));
            if (fault == "oversized") BinaryPrimitives.WriteInt32BigEndian(handshake, int.MaxValue);
            if (fault == "modified") handshake[^1] ^= 1;
            await replacement.WriteAsync(handshake, ct);
            if (fault == "replay")
            {
                Assert.Equal(new LivePipeFrame(0, 0, ""), await Next());
                await replacement.WriteAsync(handshake, ct);
            }
        }
        var error = await Assert.ThrowsAsync<IOException>(() => viewer.WaitAsync(ct));
        Assert.DoesNotContain(owner.Invitation, error.ToString());
        Assert.False(_frames.Reader.TryRead(out _));
    }

    [Fact]
    public async Task AnAuthenticatedViewerCannotIssueCommands()
    {
        using var owner = Start();
        var scope = new LivePipe.Scope(_profile, _reader, _id);
        var key = Key(owner);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = limit.Token;
        using var viewer = new NamedPipeClientStream(".", scope.Name(key), PipeDirection.InOut, PipeSettings);
        await viewer.ConnectAsync(ct);
        var nonces = RandomNumberGenerator.GetBytes(64);
        await viewer.ReadExactlyAsync(nonces.AsMemory(0, 32), ct);
        await viewer.WriteAsync(nonces.AsMemory(32), ct);
        var material = HKDF.DeriveKey(HashAlgorithmName.SHA256, key, 96, nonces, scope.Binding);
        var proof = new byte[32];
        await viewer.ReadExactlyAsync(proof, ct);
        Assert.True(CryptographicOperations.FixedTimeEquals(proof, material.AsSpan(0, 32)));
        await viewer.WriteAsync(material.AsMemory(32, 32), ct);
        await viewer.ReadExactlyAsync(new byte[36], ct);
        Assert.True(owner.Connected);
        await viewer.WriteAsync("/stop\n"u8.ToArray(), ct);
        await owner.Completion.WaitAsync(ct);
        Assert.True(owner.Closed);
        Assert.Single(_reader.Messages(_id));
        Assert.Equal("A private draft", _reader.Get(_id)!.Draft);
    }

    [Fact]
    public async Task ChatAndProfileCannotBeChangedToFollowAnotherOwnersReply()
    {
        using var owner = Start();
        var other = _owner.Create().Id;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Assert.NotEqual(new LivePipe.Scope(_profile, _reader, _id).Name(Key(owner)),
            new LivePipe.Scope(_profile, _reader, other).Name(Key(owner)));
        timeout.CancelAfter(TimeSpan.FromMilliseconds(200));
        var error = await Record.ExceptionAsync(() => LivePipe.ObserveAsync(_profile, _reader, other,
            owner.Invitation, f => _frames.Writer.TryWrite(f), timeout.Token));
        Assert.True(error is IOException or OperationCanceledException);
        Assert.False(owner.Connected);
        Assert.False(_frames.Reader.TryRead(out _));
        var inappropriate = new Profile(_profile.Root, "second");
        Assert.Throws<IOException>(() => LivePipe.Create(inappropriate, _owner, _id));
        var valid = Listen(owner);
        Assert.Equal(0, (await Next()).Revision);
        owner.Dispose();
        await valid.WaitAsync(TimeSpan.FromSeconds(5), Token);
    }
}
