using Hermes.Messaging;
using Hermes.Storage;

namespace Hermes.Application.Tests;

public sealed partial class MessagingTransferTests : IDisposable
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Current = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Current;
    }

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("Hermes-PrivateTransfer-");
    private readonly Clock _clock = new();
    private readonly TelegramRecipient _address = new("918", "41", "41", "7");
    private readonly Dictionary<string, string> _environment = new()
    {
        ["TELEGRAM_BOT_TOKEN"] = "918:test_bot_key",
        ["TELEGRAM_ALLOWED_USERS"] = "41,42",
        ["API_SERVER_KEY"] = "private-operator-key"
    };
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly Profile _profile;
    private AgentHost _owner;
    private int _providerCalls;
    private string? _session;
    private long _revision;
    private readonly Dictionary<string, string> _publications = [];
    private readonly List<string> _disclosed = [];
    private bool _current = true;
    private bool _accept = true;
    private bool _failAfterPublication;
    private bool _canDisclose = true;
    private string _journal = Guid.NewGuid().ToString("N");

    public MessagingTransferTests()
    {
        _profile = new Profile(_root.FullName, "private");
        _owner = Open(_profile);
    }

    public void Dispose()
    {
        _owner.Dispose();
        _root.Delete(true);
        Assert.Equal(0, _providerCalls);
    }

    private string? Read(string name) => _environment.GetValueOrDefault(name);
    private AgentHost Open(Profile profile) => new(profile, _ =>
    {
        Interlocked.Increment(ref _providerCalls);
        throw new Exception("Provider access is forbidden.");
    }) { TransferClock = _clock, TransferEnvironment = Read };

    private MessagingConversations Conversations(AgentHost? owner = null) =>
        new(_profile.Home, _owner.Settings, _ =>
        {
            Interlocked.Increment(ref _providerCalls);
            throw new Exception("Provider access is forbidden.");
        }, Read, () => _owner.Pause.IsPaused, owner ?? _owner);

    private Profile Sender => new(Path.Combine(_profile.Home, "messaging"), _address.ScopeId);
    private SessionStore SenderStore() => new(Sender.SessionsPath, Sender.Name);

    private void Restart()
    {
        _owner.Dispose();
        _owner = Open(_profile);
    }

    private MessagingTransfer Claim(TransferAction action, string id = "", TelegramRecipient? recipient = null,
        long? sentAt = null)
    {
        _clock.Current = _clock.Current.AddSeconds(1);
        var revision = _revision;
        var prior = _session;
        bool Current() => _current && revision == _revision && prior == _session;
        return new(recipient ?? _address, Guid.NewGuid().ToString("N"), revision, prior, action, id, Current,
            (operation, session, reply) =>
            {
                if (!_accept || !Current() || !_publications.TryAdd(operation, session)) return false;
                Assert.Equal(id, operation);
                Assert.DoesNotContain("private line", reply);
                _session = session;
                _revision++;
                if (_failAfterPublication) throw new IOException("lost commit");
                return true;
            }, operation => _publications.GetValueOrDefault(operation), text =>
            {
                if (!Current() || !_canDisclose) return false;
                _disclosed.Add(text);
                return true;
            }, _journal, sentAt ?? _clock.Current.ToUnixTimeSeconds());
    }

    private Task<MessagingControlResult?> Run(TransferAction action, string id = "", TelegramRecipient? recipient = null) =>
        Conversations().TransferAsync(Claim(action, id, recipient), Token);

    private async Task<MessagingHome> Pin()
    {
        var ack = await Run(TransferAction.RequestHome);
        var status = _owner.TransferStatus();
        Assert.Null(status.Home);
        var candidate = Assert.Single(status.Candidates);
        Assert.Contains(candidate.Id, ack!.Reply);
        var review = _owner.ReviewHome(candidate.Id);
        Assert.Null(review.Previous);
        Assert.Equal(_address.ThreadId, review.Candidate.ThreadId);
        return _owner.PinHome(review);
    }

    private async Task<MessagingTransferReview> Prepare()
    {
        await Pin();
        var source = _owner.CreateInteractiveChat("Source name");
        _owner.Store.Append(source.Id, new("user", "private line"));
        _owner.Store.SaveDraft(source.Id, "private draft");
        var review = _owner.ReviewTransfer(source.Id, "Send this line.\nOnly this line.");
        Assert.DoesNotContain("Source name", review.PullReply);
        Assert.DoesNotContain("private", review.PullReply.Replace("private chat", "chat"));
        var offer = _owner.OfferTransfer(review);
        Assert.False(offer.Pulled);
        Assert.Equal(review.Id, offer.Id);
        Assert.Throws<InvalidOperationException>(() => _owner.OfferTransfer(review));
        Assert.Empty(_disclosed);
        return review;
    }

    [Fact]
    public async Task DelayedUpdatesMustPostdateBothApprovalAndTheFirstSuccessfulPull()
    {
        await Pin();
        var review = _owner.ReviewTransfer(_owner.CreateChat().Id, "A new offer.");
        var tooEarly = Claim(TransferAction.Pull);
        _clock.Current = _clock.Current.AddSeconds(3);
        _owner.OfferTransfer(review);
        long approved = _clock.Current.ToUnixTimeSeconds();
        var route = Conversations();
        Assert.NotNull(await route.TransferAsync(tooEarly, Token));
        foreach (long at in new[] { 0L, approved, approved - 150, approved + 120 })
            Assert.NotNull(await route.TransferAsync(Claim(TransferAction.Pull, sentAt: at), Token));
        Assert.Empty(_disclosed);
        var prePull = Claim(TransferAction.Accept, review.Id);
        Assert.Null(await Run(TransferAction.Pull));
        long pulled = _clock.Current.ToUnixTimeSeconds();
        Assert.NotNull(await route.TransferAsync(prePull, Token));
        Assert.NotNull(await route.TransferAsync(Claim(TransferAction.Accept, review.Id, sentAt: pulled), Token));
        Assert.Empty(_publications);
        Assert.Null(await Run(TransferAction.Accept, review.Id));
        Assert.Single(_publications);
    }

    [Fact]
    public async Task PrivatePullAndExplicitAcceptancePreserveBothExistingChatsWithoutAProvider()
    {
        string previous;
        using (var store = SenderStore())
        {
            _session = previous = store.Create("Prior").Id;
            store.Append(previous, new("user", "earlier message"));
        }
        var review = await Prepare();
        Restart();
        Assert.NotNull(await Run(TransferAction.Accept, review.Id));
        Assert.Empty(_publications);
        Assert.Null(await Run(TransferAction.Pull));
        Assert.Equal(review.PullReply, Assert.Single(_disclosed));
        Assert.True(_owner.TransferStatus().Offer!.Pulled);
        Assert.Equal(previous, _session);
        Assert.NotNull(await Run(TransferAction.Accept, Guid.NewGuid().ToString("N")));
        Assert.Empty(_publications);
        Restart();
        Assert.Null(await Run(TransferAction.Accept, review.Id));
        Assert.NotEqual(previous, _session);
        Assert.Equal(_session, _publications[review.Id]);
        Assert.Null(_owner.TransferStatus().Offer);
        Assert.NotNull(await Run(TransferAction.Accept, review.Id));
        Assert.NotNull(await Run(TransferAction.Pull));
        Assert.Single(_disclosed);
        var original = Assert.Single(_owner.Store.List());
        Assert.Equal("private draft", original.Draft);
        Assert.Equal("private line", Assert.Single(_owner.Store.Messages(original.Id)).Content);
        using var recipient = SenderStore();
        Assert.Equal(2, recipient.List().Count);
        Assert.Equal("earlier message", Assert.Single(recipient.Messages(previous)).Content);
        var target = recipient.Get(_session!)!;
        Assert.Null(target.Workspace);
        Assert.Null(target.ParentId);
        Assert.False(target.ApiManaged);
        var row = Assert.Single(recipient.Messages(_session!));
        Assert.Equal("user", row.Role);
        Assert.EndsWith(review.Note, row.Content);
        var input = new IncomingMessage("telegram", "918", "41", "41", "7", "99", "/retry", true, false);
        var retry = await Conversations().ControlAsync(_session, input, new(MessagingCommand.Retry, ""), Token);
        Assert.Null(retry.SessionId);
        Assert.Equal(2, recipient.List().Count);
    }

    [Fact]
    public async Task StaleOrUnauthorizedClaimsCannotRevealNotesOrSwitchChats()
    {
        var review = await Prepare();
        foreach (var other in new[]
        {
            _address with { ThreadId = null }, _address with { ThreadId = "8" }, _address with { BotId = "101" },
            _address with { SenderId = "42", ChatId = "42" }, _address with { ChatId = "-99" }
        })
            Assert.NotNull(await Run(TransferAction.Pull, recipient: other));
        _current = false;
        Assert.NotNull(await Run(TransferAction.Pull));
        _current = true;
        _canDisclose = false;
        Assert.NotNull(await Run(TransferAction.Pull));
        Assert.False(_owner.TransferStatus().Offer!.Pulled);
        _canDisclose = true;
        _environment["TELEGRAM_ALLOWED_USERS"] = "42";
        Assert.NotNull(await Run(TransferAction.Pull));
        _environment["TELEGRAM_ALLOWED_USERS"] = "41";
        _owner.Pause.Engage("sensitive pause reason");
        Assert.DoesNotContain("sensitive", (await Run(TransferAction.Pull))!.Reply);
        _owner.Pause.Resume();
        Assert.Empty(_disclosed);
        Assert.Null(await Run(TransferAction.Pull));
        _environment["TELEGRAM_BOT_TOKEN"] = "999:wrong_bot";
        Assert.NotNull(await Run(TransferAction.Accept, review.Id));
        _environment["TELEGRAM_BOT_TOKEN"] = "918:new_key";
        string original = _journal;
        _journal = Guid.NewGuid().ToString("N");
        Assert.NotNull(await Run(TransferAction.Accept, review.Id));
        _journal = original;
        _revision++;
        Assert.NotNull(await Run(TransferAction.Accept, review.Id));
        Assert.NotNull(await Run(TransferAction.Pull));
        Assert.Single(_disclosed);
        Assert.Empty(_publications);
        using var recipient = SenderStore();
        Assert.Empty(recipient.List());
    }

    [Fact]
    public async Task FreshAcceptAfterLostPublishUsesExactlyOneCommittedCreationReceipt()
    {
        var review = await Prepare();
        Assert.Null(await Run(TransferAction.Pull));
        _accept = false;
        Assert.NotNull(await Run(TransferAction.Accept, review.Id));
        Assert.Empty(_publications);
        Assert.Null(_session);
        string reserved;
        using (var store = SenderStore()) reserved = Assert.Single(store.List()).Id;
        Restart();
        _accept = true;
        Assert.Empty(_publications);
        Assert.Null(await Run(TransferAction.Accept, review.Id));
        Assert.Equal(reserved, _session);
        using var recipient = SenderStore();
        Assert.Single(recipient.List());
        Assert.Single(recipient.Messages(reserved));
    }

    [Fact]
    public async Task PublicationOutlivingAStoreRollbackCannotRetargetAYoungerChat()
    {
        var review = await Prepare();
        Assert.Null(await Run(TransferAction.Pull));
        _failAfterPublication = true;
        Assert.NotNull(await Run(TransferAction.Accept, review.Id));
        Assert.Single(_publications);
        Assert.NotNull(_owner.TransferStatus().Offer);
        Restart();
        using var recipient = SenderStore();
        var newer = recipient.Create("Younger").Id;
        _session = newer;
        _revision++;
        Assert.NotNull(await Run(TransferAction.Pull));
        Assert.Single(_disclosed);
        Assert.NotNull(await Run(TransferAction.Accept, review.Id));
        Assert.Equal(newer, _session);
        Assert.Single(_publications);
        Assert.Null(_owner.TransferStatus().Offer);
        Assert.Equal(2, recipient.List().Count);
    }

    [Fact]
    public async Task ArchiveRenameQueueAndOperatorCancellationAreRecheckedAcrossClients()
    {
        var review = await Prepare();
        using var other = Open(_profile);
        var before = other.TransferStatus().Offer!;
        Assert.Null(await Run(TransferAction.Pull));
        Assert.Throws<InvalidOperationException>(() => other.CancelTransfer(before));
        var input = other.Store.EnqueueInput(review.SourceSessionId, "held", []);
        Assert.NotNull(await Run(TransferAction.Accept, review.Id));
        other.Store.RemoveQueuedInput(review.SourceSessionId, input.Id);
        other.Store.Rename(review.SourceSessionId, "changed");
        Assert.NotNull(await Run(TransferAction.Accept, review.Id));
        other.CancelTransfer(other.TransferStatus().Offer!);
        Assert.Null(_owner.TransferStatus().Offer);
        var next = _owner.ReviewTransfer(review.SourceSessionId, "next");
        other.Store.Archive(review.SourceSessionId, true);
        other.Store.Archive(review.SourceSessionId, false);
        Assert.Throws<InvalidOperationException>(() => _owner.OfferTransfer(next));
        Assert.Empty(_publications);
    }

    [Fact]
    public async Task ReviewCannotCrossHostsProfilesOrExpiryAndRevocationWorksWhilePaused()
    {
        await Run(TransferAction.RequestHome);
        var first = _owner.ReviewHome(Assert.Single(_owner.TransferStatus().Candidates).Id);
        using var same = Open(_profile);
        using var different = Open(new Profile(_root.FullName, "other"));
        Assert.Throws<InvalidOperationException>(() => same.PinHome(first));
        Assert.Throws<InvalidOperationException>(() => different.PinHome(first));
        _clock.Current = first.ExpiresAt;
        Assert.Throws<InvalidOperationException>(() => _owner.PinHome(first));
        var home = await Pin();
        var session = _owner.CreateChat();
        var review = _owner.ReviewTransfer(session.Id, "short");
        Assert.Throws<InvalidOperationException>(() => same.OfferTransfer(review));
        Assert.Throws<InvalidOperationException>(() => different.OfferTransfer(review));
        _clock.Current = review.ExpiresAt;
        Assert.Throws<InvalidOperationException>(() => _owner.OfferTransfer(review));
        _owner.OfferTransfer(_owner.ReviewTransfer(session.Id, "short"));
        _owner.Pause.Engage();
        _owner.RevokeHome(home);
        Assert.Null(same.TransferStatus().Home);
        Assert.Null(same.TransferStatus().Offer);
        Assert.Null(different.TransferStatus().Home);
        Assert.NotNull(await Conversations(different).TransferAsync(Claim(TransferAction.RequestHome), Token));
        Assert.Empty(different.TransferStatus().Candidates);
    }

    [Fact]
    public async Task PlainNotesRejectCredentialsInvitesCommandsHiddenControlsAndExcessBytes()
    {
        await Pin();
        var session = _owner.CreateChat();
        foreach (string note in new[]
        {
            " ", "/foo", "a\n /stop", "@file:project", "x\u202Ehide", "line\0tail", "private-operator-key",
            "918:test_bot_key", "hermes-live:", $"visit HERMES-LIVE:{new string('a', 43)}",
            new string('a', 2001), new string('界', 1600)
        })
            Assert.Throws<ArgumentException>(() => _owner.ReviewTransfer(session.Id, note));
        Assert.Null(_owner.TransferStatus().Offer);
        Assert.Empty(_disclosed);
        var maximum = _owner.ReviewTransfer(session.Id, new string('a', 2000));
        Assert.True(maximum.PullReply.Length <= 3500);
    }
}
