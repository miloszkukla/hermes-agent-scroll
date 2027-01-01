using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Hermes.Messaging;

namespace Hermes.Application.Tests;

public sealed partial class MessagingTransferTests
{
    private sealed class TelegramTransport : HttpMessageHandler
    {
        internal readonly List<string> Sent = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            static HttpResponseMessage Reply(object result) => new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { ok = true, result })
            };
            Assert.Equal("api.telegram.org", request.RequestUri!.Host);
            if (request.RequestUri.AbsolutePath == "/bot918:test_bot_key/getMe")
                return Reply(new { id = 918, is_bot = true, username = "FixtureBot", has_topics_enabled = true });
            Assert.Equal("/bot918:test_bot_key/sendMessage", request.RequestUri.AbsolutePath);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            Assert.Equal(41L, body.GetProperty("chat_id").GetInt64());
            Assert.Equal(7, body.GetProperty("message_thread_id").GetInt32());
            Assert.True(body.GetProperty("protect_content").GetBoolean());
            Assert.True(body.GetProperty("link_preview_options").GetProperty("is_disabled").GetBoolean());
            Sent.Add(body.GetProperty("text").GetString()!);
            return Reply(new { message_id = 100 + Sent.Count, chat = new { id = 41, type = "private" },
                is_topic_message = true, message_thread_id = 7 });
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrivateTelegramPipelineUsesOneDisclosureAndSelectsOnceAcrossRestarts(bool revokeInFlight)
    {
        using var remote = new TelegramTransport();
        using var client = new HttpClient(remote);
        string journal = Path.Combine(_profile.Home, "messaging.db");
        _clock.Current = DateTimeOffset.UtcNow.AddSeconds(-20);
        async Task<string?> Deliver(int update, string text)
        {
            _clock.Current = _clock.Current.AddSeconds(1);
            var adapter = new TelegramAdapter(Assert.Single(AdapterSettings.Load(Read)), client);
            await adapter.IdentifyAsync(Token);
            var raw = JsonSerializer.SerializeToElement(new
            {
                update_id = update,
                message = new
                {
                    message_id = update, date = _clock.Current.ToUnixTimeSeconds(),
                    from = new { id = 41, is_bot = false }, chat = new { id = 41, type = "private" },
                    text, is_topic_message = true, message_thread_id = 7
                }
            });
            var input = Assert.IsType<IncomingMessage>(adapter.Parse(raw));
            Assert.Equal(_address.ScopeId, input.ScopeId);
            using var ledger = new MessageLedger(journal);
            var route = Conversations();
            var pump = new MessagePump(ledger, adapter, route.CreateAsync, route.RespondAsync, transfer: async (request, ct) =>
            {
                var result = await route.TransferAsync(request, ct);
                if (update == 2 && revokeInFlight)
                {
                    // The pull has committed, but the platform request has not begun yet.
                    using var other = Open(_profile);
                    var state = other.TransferStatus();
                    Assert.True(state.Offer?.Pulled);
                    Assert.Single(remote.Sent);
                    other.RevokeHome(state.Home!);
                }
                return result;
            });
            pump.Offer(input);
            pump.Offer(input);
            await pump.DrainAsync(Token);
            return ledger.GetRoute(input.ScopeId);
        }

        Assert.Null(await Deliver(1, "/sethome"));
        var id = Assert.Single(_owner.TransferStatus().Candidates).Id;
        Assert.Contains(id, Assert.Single(remote.Sent));
        _owner.PinHome(_owner.ReviewHome(id));
        var origin = _owner.CreateChat("Local origin");
        var review = _owner.ReviewTransfer(origin.Id, "One reviewed line");
        _owner.OfferTransfer(review);
        Assert.Single(remote.Sent);
        Assert.Null(await Deliver(2, "/handoff pull"));
        Assert.Equal(review.PullReply, remote.Sent[1]);
        if (revokeInFlight)
        {
            Assert.Null(_owner.TransferStatus().Home);
            Restart();
            Assert.Null(await Deliver(2, "/handoff pull"));
            Assert.Equal(2, remote.Sent.Count);
            Assert.Null(await Deliver(3, "/handoff pull"));
            Assert.Null(await Deliver(4, "/handoff accept " + review.Id));
            Assert.Single(remote.Sent, m => m.Contains("One reviewed line", StringComparison.Ordinal));
            Assert.Empty(_owner.Store.Messages(origin.Id));
            return;
        }
        Assert.True(_owner.TransferStatus().Offer!.Pulled);

        Restart();
        Assert.Null(await Deliver(2, "/handoff pull"));
        Assert.Equal(2, remote.Sent.Count);
        string accept = "/handoff accept " + review.Id;
        var selected = Assert.IsType<string>(await Deliver(3, accept));
        Assert.Equal(selected, await Deliver(3, accept));
        Assert.Equal(3, remote.Sent.Count);
        Assert.DoesNotContain("One reviewed line", remote.Sent[2]);
        Assert.Null(_owner.TransferStatus().Offer);
        using var recipient = SenderStore();
        Assert.Equal(selected, Assert.Single(recipient.List()).Id);
        Assert.EndsWith(review.Note, Assert.Single(recipient.Messages(selected)).Content);
        Assert.Empty(_owner.Store.Messages(origin.Id));
        Assert.Equal(-1, File.ReadAllBytes(journal).AsSpan().IndexOf(Encoding.UTF8.GetBytes(review.Note)));
    }

    [Fact]
    public async Task ReplacingDestinationProofRequiresFreshReviewEvenInSameFolder()
    {
        var review = await Prepare();
        Assert.Null(await Run(TransferAction.Pull));
        string marker = Assert.Single(Directory.GetFiles(Sender.Home, "*.transfer.hermes-live-*"));
        File.Move(marker, marker + ".before");
        File.Copy(marker + ".before", marker);
        Assert.NotNull(await Run(TransferAction.Accept, review.Id));
        Assert.NotNull(await Run(TransferAction.Pull));
        Assert.Single(_disclosed);
        Assert.Empty(_publications);
    }

    [Fact]
    public async Task BusyLeaseAndChangedPermissionStopEvenAnApprovedNote()
    {
        var review = await Prepare();
        var lease = Path.Combine(_profile.Home, "leases", Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(review.SourceSessionId))));
        using (new FileStream(lease, FileMode.Open, FileAccess.Write, FileShare.None))
            Assert.NotNull(await Run(TransferAction.Pull));
        Assert.Empty(_disclosed);
        Assert.Null(await Run(TransferAction.Pull));
        _environment.Remove("TELEGRAM_ALLOWED_USERS");
        Assert.NotNull(await Run(TransferAction.Accept, review.Id));
        Assert.Empty(_publications);
        using var sender = SenderStore();
        Assert.Empty(sender.List());
    }
}
