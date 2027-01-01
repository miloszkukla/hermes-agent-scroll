using System.Threading.Channels;
using Hermes.Storage;

namespace Hermes.Application.Tests;

public sealed partial class LivePipeTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesLive-");
    private readonly Profile _profile;
    private readonly SessionStore _owner;
    private readonly SessionStore _reader;
    private readonly string _id;
    private readonly long _head;
    private readonly Channel<LivePipeFrame> _frames = Channel.CreateUnbounded<LivePipeFrame>();
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public LivePipeTests()
    {
        _profile = new Profile(_root.FullName);
        _owner = new(_profile.SessionsPath);
        _reader = new(_profile.SessionsPath);
        _id = _owner.Create("Private").Id;
        _head = _owner.Append(_id, new("user", "A private question")).Sequence;
        _owner.SaveDraft(_id, "A private draft");
    }

    private LivePipe Start() => LivePipe.Create(_profile, _owner, _id);

    private Task Listen(LivePipe owner) => LivePipe.ObserveAsync(_profile, _reader, _id,
        owner.Invitation, f => _frames.Writer.TryWrite(f), Token);

    private async Task<LivePipeFrame> Next() =>
        await _frames.Reader.ReadAsync(Token).AsTask().WaitAsync(TimeSpan.FromSeconds(15), Token);

    public void Dispose()
    {
        _reader.Dispose();
        _owner.Dispose();
        _root.Delete(true);
    }

    [Fact]
    public async Task OnlyTheExactCanonicalInvitationIsAccepted()
    {
        using var owner = Start();
        string key = owner.Invitation;
        Assert.True(LivePipe.ValidInvitation(key));
        Assert.Equal(55, key.Length);
        Assert.StartsWith("hermes-live:", key);
        foreach (var bad in new[] { null, "", key[12..], key + "=", " " + key, "Hermes-live:" + key[12..],
            key[..^1] + "B", key[..^1] + "+", key[..^1] + "\n", key[..^1] + "/" })
            Assert.False(LivePipe.ValidInvitation(bad));
        var error = await Assert.ThrowsAsync<IOException>(() =>
            LivePipe.ObserveAsync(_profile, _reader, _id, key + "=", _ => Assert.Fail(), Token));
        Assert.DoesNotContain(key, error.ToString());
        Assert.DoesNotContain(key, owner.ToString());
        Assert.DoesNotContain("private", new LivePipeFrame(1, _head, "private").ToString());
        using var second = Start();
        Assert.NotEqual(key, second.Invitation);
        owner.Dispose();
        second.Dispose();
        await Task.WhenAll(owner.Completion, second.Completion).WaitAsync(TimeSpan.FromSeconds(5), Token);
    }

    [Fact]
    public async Task CopiedDatabaseAndMatchingProfileNameCannotReuseTheOriginalInvitation()
    {
        var source = new Profile(Path.Combine(_root.FullName, "source"));
        var other = new Profile(Path.Combine(_root.FullName, "copy"));
        string id;
        using (var seed = new SessionStore(source.SessionsPath))
        {
            id = seed.Create("Original").Id;
            seed.Append(id, new("user", "question"));
        }
        File.Copy(source.SessionsPath, other.SessionsPath);
        using var original = new SessionStore(source.SessionsPath);
        using var copy = new SessionStore(other.SessionsPath);
        Assert.Equal(original.Get(id), copy.Get(id));
        using var owner = LivePipe.Create(source, original, id);
        Assert.NotEqual(new LivePipe.Scope(source, original, id).Name(Key(owner)),
            new LivePipe.Scope(other, copy, id).Name(Key(owner)));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(250));
        var error = await Record.ExceptionAsync(() => LivePipe.ObserveAsync(other, copy, id,
            owner.Invitation, f => _frames.Writer.TryWrite(f), timeout.Token));
        Assert.True(error is IOException or OperationCanceledException);
        Assert.False(owner.Connected);
        Assert.False(_frames.Reader.TryRead(out _));
        owner.Dispose();
        await owner.Completion.WaitAsync(TimeSpan.FromSeconds(5), Token);
    }

    [Fact]
    public async Task SnapshotsAreReplacementsBoundToCommittedRowsAndNeverWrittenBack()
    {
        var marker = _owner.ChangeMarker();
        using var owner = Start();
        owner.Publish(_head, "earlier value");
        owner.Publish(_head, "one λ 🌍");
        var listening = Listen(owner);
        Assert.Equal(new LivePipeFrame(0, 0, ""), await Next());
        Assert.True(owner.Connected);
        var first = await Next();
        Assert.Equal(new LivePipeFrame(2, _head, "one λ 🌍"), first);
        owner.Publish(_head, "second");
        Assert.Equal(new LivePipeFrame(3, _head, "second"), await Next());
        Assert.Equal(marker, _owner.ChangeMarker());
        var next = _owner.Append(_id, new("assistant", "committed")).Sequence;
        owner.Publish(_head, "obsolete partial");
        Assert.Equal(new LivePipeFrame(4, next, ""), await Next());
        owner.Publish(next, "another segment");
        Assert.Equal(new LivePipeFrame(5, next, "another segment"), await Next());
        owner.Dispose();
        await listening.WaitAsync(TimeSpan.FromSeconds(5), Token);
        await owner.Completion.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.True(owner.Closed);
        Assert.False(owner.Connected);
        Assert.False(_frames.Reader.TryRead(out _));
        Assert.Equal("A private draft", _reader.Get(_id)!.Draft);
        Assert.Equal(["A private question", "committed"], _reader.Messages(_id).Select(x => x.Content));
    }

    [Fact]
    public async Task BytesAreBoundedBeforeWritingAndUnsafePreviewsClear()
    {
        using var owner = Start();
        var listening = Listen(owner);
        await Next();
        string limit = new('λ', LivePipe.MaxTextBytes / 2);
        owner.Publish(_head, limit);
        Assert.Equal(limit, (await Next()).Text);
        foreach (var unsafeText in new[] { limit + "a", new string('a', LivePipe.MaxTextBytes + 1),
            "paste " + owner.Invitation, "\u001b[2J", "dangerous\u202e" })
        {
            owner.Publish(_head, unsafeText);
            Assert.Empty((await Next()).Text);
        }
        owner.Dispose();
        await listening.WaitAsync(TimeSpan.FromSeconds(5), Token);
    }

    [Fact]
    public async Task ASingleViewerWinsAndACancelledViewNeverCancelsThePublisher()
    {
        using var owner = Start();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attached = 0;
        async Task View()
        {
            try
            {
                await LivePipe.ObserveAsync(_profile, _reader, _id, owner.Invitation, f =>
                {
                    if (f.Revision == 0) Interlocked.Increment(ref attached);
                    else delivered.TrySetResult();
                }, cancel.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
        }
        var a = View();
        var b = View();
        owner.Publish(_head, "only one may observe this");
        await delivered.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        cancel.Cancel();
        await Task.WhenAll(a, b, owner.Completion).WaitAsync(TimeSpan.FromSeconds(8), Token);
        Assert.Equal(1, attached);
        Assert.True(owner.Closed);
        owner.Publish(_head, "ignored");
        Assert.True(_owner.Append(_id, new("assistant", "finished")).Sequence > _head);
    }

    [Fact]
    public async Task ASuspendedViewerDoesNotHoldThePublisherOrBuildUpAnUnboundedQueue()
    {
        using var owner = Start();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var viewing = LivePipe.ObserveAsync(_profile, _reader, _id, owner.Invitation, f =>
        {
            if (f.Revision > 0) return;
            entered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(15), Token);
        }, Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            string full = new('z', LivePipe.MaxTextBytes);
            var publishing = Task.Run(() =>
            {
                for (int i = 0; i < 50_000; i++) owner.Publish(_head, full);
                owner.Dispose();
            }, Token);
            await publishing.WaitAsync(TimeSpan.FromSeconds(3), Token);
            Assert.True(owner.Closed);
        }
        finally { release.Set(); }
        try { await viewing.WaitAsync(TimeSpan.FromSeconds(10), Token); }
        catch (IOException) { }
        await owner.Completion.WaitAsync(TimeSpan.FromSeconds(5), Token);
    }

    [Theory]
    [InlineData("archive")]
    [InlineData("delete")]
    [InlineData("model")]
    [InlineData("database")]
    [InlineData("home")]
    public async Task AReplacementOrChangedSessionEndsTheViewBeforeMoreText(string change)
    {
        if (OperatingSystem.IsWindows() && change is "database" or "home") return;
        using var owner = Start();
        var listener = Listen(owner);
        await Next();
        switch (change)
        {
            case "archive": _owner.Archive(_id, true); break;
            case "delete": _owner.Delete(_id); break;
            case "model": _owner.SetModel(_id, "replacement"); break;
            case "database":
                File.Move(_profile.SessionsPath, _profile.SessionsPath + ".old");
                File.Copy(_profile.SessionsPath + ".old", _profile.SessionsPath);
                break;
            case "home":
                Directory.Move(_profile.Home, _profile.Home + ".old");
                Directory.CreateDirectory(_profile.Home);
                foreach (string file in Directory.GetFiles(_profile.Home + ".old", "conversations.db*"))
                    File.Move(file, Path.Join(_profile.Home, Path.GetFileName(file)));
                break;
        }
        owner.Publish(_head, "withheld");
        await Assert.ThrowsAsync<IOException>(() => listener.WaitAsync(TimeSpan.FromSeconds(8), Token));
        await owner.Completion.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.True(owner.Closed);
        Assert.False(_frames.Reader.TryRead(out _));
    }

    [Fact]
    public async Task IneligibleScopesAreRejectedAndWaitingInvitationsExpire()
    {
        using var foreign = new SessionStore(_profile.SessionsPath, "foreign");
        using var memory = new SessionStore(":memory:");
        var shared = _owner.Create(apiManaged: true);
        var archived = _owner.Create();
        _owner.Archive(archived.Id, true);
        Assert.Throws<IOException>(() => LivePipe.Create(_profile, foreign, _id));
        Assert.Throws<IOException>(() => LivePipe.Create(_profile, memory, memory.Create().Id));
        Assert.Throws<IOException>(() => LivePipe.Create(_profile, _owner, shared.Id));
        Assert.Throws<IOException>(() => LivePipe.Create(_profile, _owner, archived.Id));
        Assert.Throws<IOException>(() => LivePipe.Create(_profile, _owner, Guid.NewGuid().ToString("N")));
        using var waiting = LivePipe.Create(_profile, _owner, _id, TimeSpan.FromMilliseconds(50));
        await waiting.Completion.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.True(waiting.Closed);
        Assert.False(waiting.Connected);
        Assert.True(waiting.ExpiresAt <= DateTimeOffset.UtcNow.AddSeconds(1));
    }
}
