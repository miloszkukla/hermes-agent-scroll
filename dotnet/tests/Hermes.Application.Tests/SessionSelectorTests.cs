using Hermes.Core;
using Hermes.LocalModels;
using Hermes.Storage;
using Microsoft.Data.Sqlite;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrivateSessionKeepsTheExplicitNewChatTitleEvenForItsFirstQueuedMessage(bool queued)
    {
        var sessions = _host.Sessions;
        var blank = sessions.New();
        var named = sessions.New("New chat", _workspace, draft: "typed draft");
        Assert.Equal("typed draft", _host.Store.Get(named.Id)!.Draft);
        Assert.False(_host.ReviewProvider(named.Id).NeedsConfirmation);
        Assert.Equal(named, sessions.OpenOrCreate("new CHAT", null, "other"));
        QueueClaim? claim = null;
        if (queued)
        {
            var input = _host.Store.EnqueueInput(named.Id, "first message", []);
            claim = new(input.Id, named.Model, _workspace, [input.Id]);
        }
        await _host.SendAsync(named.Id, "first message", cancellationToken: Token,
            expectedSettings: _host.Settings, queued: claim);
        Assert.Equal(named.Id, sessions.ResolveTitle("New chat").Id);
        Assert.Equal("New chat", _host.Store.Get(named.Id)!.Title);
        await _host.SendAsync(blank.Id, "auto title", cancellationToken: Token);
        Assert.Equal("auto title", _host.Store.Get(blank.Id)!.Title);
        Assert.Empty(_host.Store.QueuedInputs(named.Id));
    }

    [Fact]
    public async Task PrivateSessionLocalModelOnlySuggestsTheTitleOnACommittedUnnamedFirstTurn()
    {
        if (!LocalServerSupport.IsSupported) return;
        var (model, engine) = LocalInputs();
        await using var local = await _host.StartLocalModelAsync(model, engine, Allow, token: Token);
        Assert.NotNull(local);
        string id = local.SessionId;
        Assert.Equal("Local model", _host.Store.Get(id)!.Title);
        using var db = new SqliteConnection($"Data Source={_profile.SessionsPath};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER reject_local BEFORE INSERT ON messages
            WHEN new.role='user' BEGIN SELECT RAISE(ABORT,'rejected'); END;
            """;
        command.ExecuteNonQuery();
        await Assert.ThrowsAsync<SqliteException>(() => local.SendAsync("private pending text", token: Token));
        Assert.Equal("Local model", _host.Store.Get(id)!.Title);
        Assert.Empty(_host.Store.Messages(id));
        command.CommandText = "DROP TRIGGER reject_local";
        command.ExecuteNonQuery();
        _host.Sessions.Rename(_host.Sessions.Capture(id), "Local model");
        await local.SendAsync("committed text", token: Token);
        Assert.Equal("Local model", _host.Store.Get(id)!.Title);
        _host.Sessions.Rename(_host.Sessions.Capture(id), "New chat");
        await local.SendAsync("more", token: Token);
        Assert.Equal("New chat", _host.Store.Get(id)!.Title);
        Assert.Empty(_provider.Requests);
    }

    [Fact]
    public void PrivateSessionUsesFrozenNumbersAndTheCurrentSavedDraft()
    {
        var sessions = _host.Sessions;
        var oldest = sessions.New("7", _workspace, draft: "draft");
        var newest = sessions.New("latest", _workspace);
        var choices = sessions.Browse(token: Token);
        var detached = sessions.New("detached");
        using var peer = new SessionStore(_profile.SessionsPath, _profile.Name);
        peer.SaveDraft(oldest.Id, "latest draft");
        Assert.Equal("latest draft", sessions.Open(sessions.Resolve("2", choices)).Draft);
        Assert.Equal(newest.Id, sessions.Resolve("[1]", choices).Id);
        Assert.Equal(detached.Id, sessions.Resolve("1").Id);
        Assert.Equal(detached.Id, sessions.Resolve("latest").Id);
        Assert.Equal(detached.Id, sessions.ResolveLatest("", Token).Id);
        Assert.Equal(newest.Id, sessions.ResolveLatest(_workspace, Token).Id);
        Assert.Equal(newest.Id, sessions.ResolveTitle("latest").Id);
        Assert.Equal(oldest.Id, sessions.ResolveTitle("7").Id);
        Assert.Equal(oldest.Id, sessions.OpenOrCreate("7").Id);
        Assert.Equal(oldest.Id, sessions.ResolveId(oldest.Id[..12].ToUpperInvariant()).Id);
        Assert.Equal(oldest.Id, sessions.Resolve("<" + oldest.Id + ">").Id);
        Assert.Throws<ArgumentException>(() => sessions.Resolve("3", choices));
        Assert.Throws<ArgumentException>(() => sessions.Resolve("0", choices));
        Assert.Throws<KeyNotFoundException>(() => sessions.ResolveLatest(_workspace + "-missing", Token));
        Assert.Throws<KeyNotFoundException>(() => sessions.Capture(oldest.Id[..8]));
        peer.Archive(newest.Id, true);
        Assert.Throws<InvalidOperationException>(() => sessions.Open(sessions.Resolve("1", choices)));
    }

    [Fact]
    public void PrivateSessionHandlesLegacyDuplicatesAndIdNameAmbiguityWithoutChoosingForTheUser()
    {
        var sessions = _host.Sessions;
        var first = _host.CreateChat("legacy");
        _host.CreateChat("Legacy");
        Assert.Throws<ArgumentException>(() => sessions.Resolve("legacy"));
        Assert.Throws<ArgumentException>(() => sessions.OpenOrCreate("LEGACY"));
        Assert.Equal(first.Id, sessions.Resolve(first.Id).Id);
        var named = sessions.New(first.Id[..12]);
        Assert.Throws<ArgumentException>(() => sessions.Resolve(named.Title));
        Assert.Equal(named.Id, sessions.ResolveTitle(named.Title).Id);
        Assert.Equal(first.Id, sessions.ResolveId(named.Title).Id);
        Assert.Equal(named.Id, sessions.Rename(sessions.Capture(named.Id), "resolved").Id);
        Assert.Equal(first.Id, sessions.ResolveId(first.Id.ToUpperInvariant()).Id);
        Assert.Empty(_provider.Requests);
    }

    [Fact]
    public void PrivateSessionNeverGrantsProviderConsentToASharedCopy()
    {
        var sessions = _host.Sessions;
        var remote = _host.Store.Create("Shared", _workspace, "model", apiManaged: true);
        _host.Store.Append(remote.Id, new("user", "shared history"));
        Assert.Throws<KeyNotFoundException>(() => sessions.Resolve(remote.Id));
        Assert.Throws<KeyNotFoundException>(() => sessions.ResolveTitle("Shared"));
        Assert.Empty(sessions.Browse(token: Token));
        var local = sessions.Branch(remote.Id, null, "Local copy");
        Assert.True(_host.ReviewProvider(local.Id).NeedsConfirmation);
        Assert.Equal(remote.Id, local.ParentId);
        Assert.False(local.ApiManaged);
        Assert.Equal(local.Id, sessions.Resolve("Local copy").Id);
        Assert.Empty(_provider.Requests);
    }

    [Fact]
    public async Task PrivateSessionRenameAndForkFailClosedDuringAnActiveTurn()
    {
        var sessions = _host.Sessions;
        var chat = sessions.New("Source", _workspace, draft: "unsent");
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _provider.Respond = async (_, token) =>
        {
            running.SetResult();
            await resume.Task.WaitAsync(token);
            return new("assistant", "ready");
        };
        var task = _host.SendAsync(chat.Id, "body", cancellationToken: Token);
        SessionChoice choice;
        try
        {
            await running.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            choice = sessions.Capture(chat.Id);
            Assert.Throws<IOException>(() => sessions.Branch(choice, "copy"));
            Assert.Throws<IOException>(() => sessions.Rename(choice, "new"));
            Assert.Throws<IOException>(() => sessions.Branch(chat.Id, null, "copy"));
        }
        finally
        {
            resume.SetResult();
            await task;
        }
        Assert.Throws<InvalidOperationException>(() => sessions.Branch(choice));
        var branch = sessions.Branch(sessions.Capture(chat.Id), "Copy");
        Assert.False(_host.ReviewProvider(branch.Id).NeedsConfirmation);
        Assert.Equal("Copy", branch.Title);
        Assert.Empty(branch.Draft);
        Assert.Equal("unsent", _host.Store.Get(chat.Id)!.Draft);
        Assert.Single(_provider.Requests);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(" ", null)]
    [InlineData("--here", null)]
    [InlineData(" --here   Name    and  details ", "Name and details")]
    [InlineData("--hereafter", "--hereafter")]
    [InlineData("Literal --here", "Literal --here")]
    [InlineData("Plan \u2600\ufe0f", "Plan \u2600\ufe0f")]
    [InlineData("E\u0301tude", "Étude")]
    public void PrivateSessionBranchAcceptsOneLeadingFlag(string? input, string? expected) =>
        Assert.Equal(expected, SessionSelector.BranchTitle(input));

    [Theory]
    [InlineData(" ")]
    [InlineData("invisible\u202etext")]
    [InlineData("hidden\u200btext")]
    [InlineData("name\0end")]
    [InlineData("\u2800")]
    [InlineData("\ufe0f")]
    [InlineData("hidden\uFE0F")]
    [InlineData("hidden\U000E0141")]
    [InlineData("a\u2066b\u2069")]
    public void PrivateSessionRejectsHiddenOrEmptyNamesWithoutLeavingAnEmptyChat(string title)
    {
        Assert.Throws<ArgumentException>(() => _host.Sessions.New(title));
        Assert.Empty(_host.Store.List());
        var maximum = string.Concat(Enumerable.Repeat("😀", 100));
        Assert.Equal(maximum, SessionSelector.ValidateTitle(maximum));
        Assert.Throws<ArgumentException>(() => SessionSelector.ValidateTitle(maximum + "x"));
    }
}
