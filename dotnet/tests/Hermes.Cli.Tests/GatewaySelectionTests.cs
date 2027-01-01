using Hermes.Gateway.Tests;

namespace Hermes.Cli.Tests;

public sealed class GatewaySelectionTests
{
    private static readonly string[] Chat = ["gateway", "chat", "-r", "chat"];

    private static object Mount(string id, string title, bool created = false) => new
    {
        session_id = id, stored_session_id = id, subscription_id = "sub-" + id, replay_epoch = "epoch",
        last_sequence = 0, execution_generation = created ? 0 : 1, revision = created ? 0 : 5,
        named_created = created, running = false, prompts = Array.Empty<string>(), open_requests = Array.Empty<string>(),
        messages = Array.Empty<string>(), pending = Array.Empty<string>(),
        info = new { title, model = "test", cwd = "/tmp", profile_id = "default", source = "cli" }
    };

    private static async Task Release(Peer peer)
    {
        var detach = await peer.RequestAsync("session.detach");
        Assert.Equal("chat", detach.Params.GetProperty("session_id").GetString());
        Assert.Equal("sub", detach.Params.GetProperty("subscription_id").GetString());
        await peer.ResultAsync(detach, new { detached = true, subscription_id = "sub" });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GatewaySearchSelectsTheExactDisplayedIdAndReleasesOriginalOnlyOnSuccess(bool native)
    {
        using var f = new CliFixture();
        var result = await GatewayTerminalFixture.Run(f, Chat, async peer =>
        {
            if (!native)
            {
                var live = await peer.RequestAsync("session.list");
                Assert.Equal("live", live.Params.GetProperty("scope").GetString());
                await peer.ResultAsync(live, new { scope = "live", sessions = Array.Empty<object>() });
            }
            var list = await peer.RequestAsync("session.list");
            Assert.Equal("stored", list.Params.GetProperty("scope").GetString());
            Assert.Equal("Budget", list.Params.GetProperty("query").GetString());
            Assert.Equal(10, list.Params.GetProperty("limit").GetInt32());
            await peer.ResultAsync(list, new
            {
                scope = "stored",
                sessions = new[] { new { session_id = "target", title = "Budget", selection_token = "frozen", message_count = 1 } }
            });
            var open = await peer.RequestAsync("session.resume");
            Assert.Equal("target", open.Params.GetProperty("session_id").GetString());
            if (native) Assert.Equal("frozen", open.Params.GetProperty("selection_token").GetString());
            else Assert.False(open.Params.TryGetProperty("selection_token", out _));
            await peer.ResultAsync(open, Mount("target", "Budget"));
            await Release(peer);
        }, selection: native, lines: "/resume --search Budget\n1\n/title\n/quit\n");
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("Gateway chats", result.Error);
        Assert.Contains("target   Budget", result.Out);
        Assert.DoesNotContain("frozen", result.Out + result.Error);
    }

    [Fact]
    public async Task GatewayRefusesAChangedChoiceWithoutLeavingCurrentConversation()
    {
        using var f = new CliFixture();
        var result = await GatewayTerminalFixture.Run(f, Chat, async peer =>
        {
            var list = await peer.RequestAsync("session.list");
            await peer.ResultAsync(list, new
            {
                scope = "stored",
                sessions = new[] { new { session_id = "target", title = "Frozen title", selection_token = "version1", message_count = 1 } }
            });
            var open = await peer.RequestAsync("session.resume");
            Assert.Equal("target", open.Params.GetProperty("session_id").GetString());
            await peer.ResultAsync(open, Mount("target", "Reassigned"));
        }, selection: true, lines: "/resume 1\n/title\n/quit\n");
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("chat   A conversation", result.Out);
        Assert.DoesNotContain("Reassigned", result.Out + result.Error);
    }

    [Theory]
    [InlineData("--name", true)]
    [InlineData("-c", false)]
    [InlineData("-c", true)]
    public async Task StartupAsksTheOwnerForTheRequestedNamedOperation(string selector, bool create)
    {
        using var f = new CliFixture();
        bool exclusive = selector == "--name";
        string[] extras = !exclusive && create ? ["--create-if-missing"] : [];
        var result = await GatewayTerminalFixture.Run(f, ["gateway", "chat", selector, "Working draft", .. extras],
            _ => Task.CompletedTask, selection: true, lines: "/title\n/quit\n", start: async peer =>
            {
                var action = await peer.RequestAsync(create ? "session.create" : "session.resume");
                Assert.Equal("Working draft", action.Params.GetProperty("title").GetString());
                Assert.Equal(exclusive, action.Params.TryGetProperty("create_only", out var flag) && flag.GetBoolean());
                if (create) Assert.Equal("cli", action.Params.GetProperty("source").GetString());
                await peer.ResultAsync(action, Mount("target", "Working draft", created: exclusive));
            });
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("target   Working draft", result.Out);
    }

    [Fact]
    public async Task BareContinueUsesTheGatewayCliSessionFamily()
    {
        using var f = new CliFixture();
        var result = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-c"],
            _ => Task.CompletedTask, selection: true, lines: "/title\n/quit\n", start: async peer =>
            {
                var resume = await peer.RequestAsync("session.resume");
                Assert.Equal("cli", resume.Params.GetProperty("latest").GetString());
                await peer.ResultAsync(resume, Mount("last", "Most recent"));
            });
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("last   Most recent", result.Out);
    }

    [Fact]
    public async Task ReviewedRenameThenBranchUsesOwnerRevisionAndMountsReturnedId()
    {
        using var f = new CliFixture();
        var result = await GatewayTerminalFixture.Run(f, Chat, async peer =>
        {
            var rename = await peer.RequestAsync("session.mutate");
            Assert.Equal("rename", rename.Params.GetProperty("operation").GetString());
            Assert.Equal("Revised", rename.Params.GetProperty("payload").GetProperty("title").GetString());
            Assert.Equal(5, rename.Params.GetProperty("expected_revision").GetInt64());
            Assert.Equal("sub", rename.Params.GetProperty("expected_subscription_id").GetString());
            await peer.ResultAsync(rename, new { session_id = "chat", operation = "rename", title = "Revised", revision = 6 });
            var branch = await peer.RequestAsync("session.mutate");
            Assert.Equal("branch", branch.Params.GetProperty("operation").GetString());
            Assert.Equal(6, branch.Params.GetProperty("expected_revision").GetInt64());
            Assert.Equal(1, branch.Params.GetProperty("expected_generation").GetInt64());
            Assert.Equal("sub", branch.Params.GetProperty("expected_subscription_id").GetString());
            Assert.Equal("Follow-up", branch.Params.GetProperty("payload").GetProperty("title").GetString());
            await peer.ResultAsync(branch, new
            {
                session_id = "chat", operation = "branch", revision = 7, branched_session_id = "copy"
            });
            var open = await peer.RequestAsync("session.resume");
            Assert.Equal("copy", open.Params.GetProperty("session_id").GetString());
            await peer.ResultAsync(open, Mount("copy", "Follow-up"));
            await Release(peer);
        }, selection: true, lines: "/rename Revised\n/fork --here Follow-up\n/title\n/quit\n");
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("chat   Revised", result.Out);
        Assert.Contains("copy   Follow-up", result.Out);
    }

    [Fact]
    public async Task ClassicOwnerNeverReceivesANamedNewOrAPrivateSaveAsAMessage()
    {
        using var f = new CliFixture();
        var result = await GatewayTerminalFixture.Run(f, Chat, _ => Task.CompletedTask,
            lines: "/new Other\n/save md notes.md\n/title\n/quit\n");
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("cannot guarantee", result.Error);
        Assert.Contains("private", result.Error);
        Assert.Contains("chat   A conversation", result.Out);
    }
}
