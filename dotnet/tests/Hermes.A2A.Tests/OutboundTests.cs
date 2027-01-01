using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Hermes.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Hermes.A2A.Tests;

public sealed class OutboundTests : IAsyncDisposable
{
    const string Access = "synthetic-peer-credential";
    const string ProfileKey = "synthetic-profile-key";
    readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("hermes-a2a-out-");
    readonly ConcurrentQueue<(string Path, string Auth, string Cookie)> _calls = [];
    readonly ConcurrentQueue<JsonElement> _bodies = [];
    readonly ConcurrentQueue<ApprovalRequest> _approvals = [];
    readonly WebApplication _app;
    string _defect = "";
    string Config => Path.Combine(_home.FullName, "a2a.json");
    string Url => _app.Urls.Single();
    static CancellationToken Token => TestContext.Current.CancellationToken;

    public OutboundTests()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        _app = builder.Build();
        _app.Use(async (context, next) =>
        {
            _calls.Enqueue((context.Request.Path.Value!, context.Request.Headers.Authorization.ToString(),
                context.Request.Headers.Cookie.ToString()));
            await next(context);
        });
        _app.MapGet("/{agent}/.well-known/{card}", (HttpContext context, string agent, string card) =>
        {
            if (_defect == "redirect") return Results.Redirect("/other/.well-known/agent-card.json");
            if (_defect == "legacy" && card == "agent-card.json") return Results.NotFound();
            if (_defect == "denied") return Results.Text(Access, statusCode: 401);
            context.Response.Cookies.Append("untrusted", "must-not-return");
            var url = _defect switch
            {
                "moved" => Url + "/other",
                "origin" => "http://127.0.0.1:9/hidden",
                "query" => Url + "/" + agent + "?token=hidden",
                _ => Url + "/" + agent
            };
            return Results.Json(new
            {
                name = agent, description = Access + " " + ProfileKey,
                skills = new[] { new { name = "general", description = "approved discovery" } },
                supportedInterfaces = new[] { new { url, tenant = _defect == "tenant" ? "other" : "one",
                    protocolBinding = "JSONRPC", protocolVersion = "1.0" } }
            });
        });
        _app.MapPost("/{agent}", async (HttpContext context, string agent) =>
        {
            var body = await context.Request.ReadFromJsonAsync<JsonElement>(context.RequestAborted);
            _bodies.Enqueue(body);
            if (_defect == "post-redirect") return Results.Redirect("/other", preserveMethod: true, permanent: false);
            if (_defect == "error") return Results.Text(Access + " " + ProfileKey, statusCode: 503);
            var id = body.GetProperty("id").GetString();
            if (body.GetProperty("method").GetString() == "GetTask")
                return Results.Json(new
                {
                    jsonrpc = "2.0", id,
                    result = new
                    {
                        id = _defect == "changed-task" ? "another" : "pending-task",
                        status = new { state = "TASK_STATE_COMPLETED" },
                        artifacts = new[] { new { parts = new[] { new { text = "delayed response" } } } }
                    }
                });
            if (_defect is "working" or "changed-task")
                return Results.Json(new
                {
                    jsonrpc = "2.0", id,
                    result = new { task = new { id = "pending-task", status = new { state = "TASK_STATE_WORKING" } } }
                });
            var contextId = body.GetProperty("params").GetProperty("message").GetProperty("contextId").GetString();
            var text = agent == "short" ? "brief" : $"longer response {agent} {Access} {ProfileKey}";
            if (_defect == "long-reply") text = new string('語', 15000);
            return Results.Json(new
            {
                jsonrpc = "2.0", id = _defect == "wrong-id" ? "unknown" : id,
                result = new
                {
                    task = new
                    {
                        id = "issued", contextId = _defect == "wrong-context" ? "another-chat" : contextId,
                        status = new { state = "TASK_STATE_COMPLETED" },
                        artifacts = new[] { new { parts = new[] { new { text } } } }
                    }
                }
            });
        });
    }

    async Task StartAsync(params string[] names)
    {
        await _app.StartAsync(Token);
        var peers = names.Select(name => new
        {
            name, url = Url + "/" + name, tokenVariable = "PEER_TOKEN_" + name,
            capabilities = new[] { "research" }, tenant = "one"
        });
        await File.WriteAllTextAsync(Config, JsonSerializer.Serialize(new { peers }), Token);
    }

    A2aTools Open(string chat = "chat", bool permit = true, string? value = Access) =>
        new(_home.FullName, chat, (approval, _) =>
        {
            _approvals.Enqueue(approval);
            return Task.FromResult(permit);
        }, [ProfileKey], variable => variable == "PEER_TOKEN_alice" || value == null ? value : value + "-" + variable);

    static Task<ToolResult> Run(A2aTools tools, string name, object args) =>
        tools.ExecuteAsync(new ToolCall("id", name, JsonSerializer.Serialize(args)), Token);

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        _home.Delete(true);
    }

    [Theory]
    [InlineData("a2a_discover")]
    [InlineData("a2a_call")]
    [InlineData("a2a_orchestrate")]
    [InlineData("a2a_list")]
    [InlineData("a2a_history")]
    public async Task DenialPreventsAllNetworkAndDatabaseEffects(string tool)
    {
        await StartAsync("alice");
        using var session = Open(permit: false);
        var result = await Run(session, tool, new { agent = "alice", capability = "*", message = "example", context_id = "ctx" });
        Assert.True(result.IsError);
        Assert.Single(_approvals);
        Assert.Empty(_calls);
        Assert.False(Directory.Exists(Path.Combine(_home.FullName, "a2a")));
    }

    [Fact]
    public async Task UnknownPeersAndMissingOrReusedCredentialsAreRejectedBeforeApproval()
    {
        await StartAsync("alice");
        using var tools = Open();
        Assert.True((await Run(tools, "a2a_call", new { agent = "unknown", message = "hello" })).IsError);
        Assert.True((await Run(tools, "a2a_discover", new { url = "https://example.invalid" })).IsError);
        Assert.True((await Run(tools, "a2a_history", new { context_id = Access })).IsError);
        using var missing = Open(value: null);
        using var shared = Open(value: ProfileKey);
        using var unattended = A2aTools.Open(_home.FullName, "chat", null);
        Assert.Empty(missing.Definitions);
        Assert.Single(missing.Warnings);
        Assert.Empty(shared.Definitions);
        Assert.Empty(unattended.Definitions);
        Assert.Empty(_approvals);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task OversizeUnicodeRepliesProduceBoundedValidJsonWithAUsableContext()
    {
        await StartAsync("alice");
        using var tools = Open();
        _defect = "long-reply";
        var result = await Run(tools, "a2a_call", new { agent = "alice", message = "example" });
        Assert.False(result.IsError, result.Content);
        Assert.InRange(result.Content.Length, 1, 24000);
        var body = JsonSerializer.Deserialize<JsonElement>(result.Content);
        Assert.True(body.GetProperty("truncated").GetBoolean());
        var peer = body.GetProperty("untrusted_peer_data");
        Assert.StartsWith("語", peer.GetProperty("reply").GetString());
        var context = peer.GetProperty("context_id").GetString();
        var history = await Run(tools, "a2a_history", new { context_id = context });
        Assert.InRange(history.Content.Length, 1, 24000);
        Assert.True(JsonSerializer.Deserialize<JsonElement>(history.Content).GetProperty("truncated").GetBoolean());
        _defect = "";
        var next = await Run(tools, "a2a_call", new { agent = "alice", context_id = context, message = "continue" });
        Assert.False(next.IsError, next.Content);
        Assert.Equal(context, _bodies.Last().GetProperty("params").GetProperty("message").GetProperty("contextId").GetString());
    }

    [Fact]
    public async Task CallsDiscloseOnlyReviewedRedactedTextAndHistoryIsScopedToTheChatAndPeer()
    {
        await StartAsync("alice", "bob");
        using var tools = Open();
        Assert.Equal(5, tools.Definitions.Count);
        var result = await Run(tools, "a2a_call", new
        {
            agent = "alice", message = $"Can you help? {ProfileKey} {Access} sk-fakekey12345678"
        });
        Assert.False(result.IsError, result.Content);
        var approval = Assert.Single(_approvals);
        var sent = Assert.Single(_bodies);
        Assert.Equal("SendMessage", sent.GetProperty("method").GetString());
        var args = sent.GetProperty("params");
        Assert.Equal("one", args.GetProperty("tenant").GetString());
        var message = args.GetProperty("message");
        var context = message.GetProperty("contextId").GetString();
        var text = message.GetProperty("parts")[0].GetProperty("text").GetString();
        Assert.Equal("Can you help? *** *** ***", text);
        Assert.Contains(text!, approval.Details);
        Assert.Contains(Url + "/alice", approval.Details);
        Assert.Equal(["/alice/.well-known/agent-card.json", "/alice"], _calls.Select(r => r.Path));
        Assert.All(_calls, r =>
        {
            Assert.Equal("Bearer " + Access, r.Auth);
            Assert.Empty(r.Cookie);
        });
        using var reopened = Open();
        var history = await Run(reopened, "a2a_history", new { context_id = context });
        Assert.False(history.IsError, history.Content);
        Assert.Contains("longer response alice", history.Content);
        foreach (var value in new[] { Access, ProfileKey, "sk-fakekey12345678" })
        {
            Assert.DoesNotContain(value, history.Content);
            Assert.DoesNotContain(value, result.Content);
            Assert.DoesNotContain(value, approval.Details);
            Assert.DoesNotContain(value, sent.ToString());
        }
        using var another = Open("other-chat");
        Assert.True((await Run(another, "a2a_history", new { context_id = context })).IsError);
        Assert.True((await Run(another, "a2a_call", new { agent = "alice", context_id = context, message = "no" })).IsError);
        Assert.True((await Run(reopened, "a2a_call", new { agent = "bob", context_id = context, message = "no" })).IsError);
        Assert.Single(_bodies);
        Assert.False((await Run(reopened, "a2a_call", new { agent = "alice", context_id = context, message = "continue" })).IsError);
        Assert.Equal(context, _bodies.Last().GetProperty("params").GetProperty("message").GetProperty("contextId").GetString());
    }

    [Theory]
    [InlineData("redirect", 0)]
    [InlineData("origin", 0)]
    [InlineData("moved", 0)]
    [InlineData("tenant", 0)]
    [InlineData("query", 0)]
    [InlineData("denied", 0)]
    [InlineData("post-redirect", 1)]
    [InlineData("error", 1)]
    [InlineData("wrong-id", 1)]
    [InlineData("wrong-context", 1)]
    public async Task CardsCannotChangeTheDestinationAndTransportErrorsNeverResend(string defect, int posts)
    {
        _defect = defect;
        await StartAsync("alice");
        using var tools = Open();
        var result = await Run(tools, "a2a_call", new { agent = "alice", message = "once" });
        Assert.True(result.IsError);
        Assert.DoesNotContain(Access, result.Content);
        Assert.DoesNotContain(ProfileKey, result.Content);
        Assert.Equal(posts, _bodies.Count);
        Assert.All(_calls, call => Assert.StartsWith("/alice", call.Path));
    }

    [Fact]
    public async Task OnlyAnAbsentCardUsesTheLegacyDiscoveryPath()
    {
        _defect = "legacy";
        await StartAsync("alice");
        using var tools = Open();
        var result = await Run(tools, "a2a_discover", new { agent = "alice" });
        Assert.False(result.IsError);
        Assert.Contains("approved discovery", result.Content);
        Assert.DoesNotContain(Access, result.Content);
        Assert.Equal(["/alice/.well-known/agent-card.json", "/alice/.well-known/agent.json"], _calls.Select(c => c.Path));
    }

    [Fact]
    public async Task CredentialsAliasedAcrossTwoPeersDisableTheToolsetBeforeNetworkAccess()
    {
        await StartAsync("alice", "bob");
        using var tools = new A2aTools(_home.FullName, "chat", (_, _) => Task.FromResult(true), [], _ => Access);
        Assert.Empty(tools.Definitions);
        Assert.Single(tools.Warnings);
        Assert.Empty(_calls);
    }

    [Theory]
    [InlineData("working", false)]
    [InlineData("changed-task", true)]
    public async Task AcceptedWorkIsPolledWithoutResendingTheMessageOrChangingTasks(string result, bool error)
    {
        _defect = result;
        await StartAsync("alice");
        using var tools = Open();
        var call = await Run(tools, "a2a_call", new { agent = "alice", message = "once" });
        Assert.Equal(error, call.IsError);
        Assert.Equal(!error, call.Content.Contains("delayed response", StringComparison.Ordinal));
        Assert.Equal(["SendMessage", "GetTask"], _bodies.Select(b => b.GetProperty("method").GetString()));
        var query = _bodies.Last().GetProperty("params");
        Assert.Equal("pending-task", query.GetProperty("id").GetString());
        Assert.Equal("one", query.GetProperty("tenant").GetString());
        Assert.False(query.TryGetProperty("message", out _));
        Assert.Single(_approvals);
    }

    [Fact]
    public async Task ListingAndHistoryExposeOnlyThisSessionWithTheRequestedLimit()
    {
        await StartAsync("alice");
        using var tools = Open();
        var answer = await Run(tools, "a2a_call", new { agent = "alice", message = "single" });
        var context = JsonSerializer.Deserialize<JsonElement>(answer.Content).GetProperty("untrusted_peer_data")
            .GetProperty("context_id").GetString();
        var list = await Run(tools, "a2a_list", new { });
        var row = JsonSerializer.Deserialize<JsonElement>(list.Content).GetProperty("untrusted_peer_data")[0];
        Assert.Equal(1, row.GetProperty("metrics").GetProperty("replies").GetInt32());
        Assert.Equal(context, row.GetProperty("conversations")[0].GetProperty("context_id").GetString());
        var last = await Run(tools, "a2a_history", new { context_id = context, limit = 1 });
        var messages = JsonSerializer.Deserialize<JsonElement>(last.Content).GetProperty("untrusted_peer_data").GetProperty("messages");
        Assert.Equal("agent", Assert.Single(messages.EnumerateArray()).GetProperty("role").GetString());
        Assert.Single(_bodies);
        Assert.Equal(3, _approvals.Count);
    }

    [Theory]
    [InlineData("all")]
    [InlineData("best")]
    [InlineData("first")]
    public async Task FanOutShowsEveryDestinationAndUsesSeparateContexts(string mode)
    {
        await StartAsync("short", "longer");
        using var tools = Open();
        var result = await Run(tools, "a2a_orchestrate", new { capability = "research", message = "compare", mode });
        Assert.False(result.IsError, result.Content);
        var request = Assert.Single(_approvals);
        Assert.Contains(Url + "/short", request.Details);
        Assert.Contains(Url + "/longer", request.Details);
        if (mode != "first")
        {
            Assert.Contains("longer response", result.Content);
            Assert.Equal(2, _bodies.Count);
            Assert.Equal(2, _bodies.Select(b => b.GetProperty("params").GetProperty("message").GetProperty("contextId").GetString()).Distinct().Count());
        }
        if (mode == "best") Assert.DoesNotContain("brief", result.Content);
        if (mode == "all") Assert.Contains("brief", result.Content);
    }
}
