using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Hermes.Core;
using Hermes.Runtime;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private static Preferences FastOptions => new()
    {
        Model = "gpt-6-astra", Protocol = ProviderKind.ChatCompletions, KeyVariable = "",
        BaseUrl = "https://api.openai.com/v1", Access = AccessMode.Chat, Fallbacks = new(Spare())
    };

    private sealed class SpeedTime : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(long seconds) => _ticks += TimeSpan.FromSeconds(seconds).Ticks;
    }

    private sealed class SpeedHttp : HttpMessageHandler
    {
        internal readonly List<string?> Tiers = [];
        internal Action<int>? Received;
        internal bool Reject;
        internal bool RequestTool;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("https://api.openai.com/v1/chat/completions", request.RequestUri!.AbsoluteUri);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            Assert.Equal("gpt-6-astra", body.GetProperty("model").GetString());
            Tiers.Add(body.TryGetProperty("service_tier", out var tier) ? tier.GetString() : null);
            Received?.Invoke(Tiers.Count);
            if (Reject)
                return new(HttpStatusCode.ServiceUnavailable) { Content = JsonContent.Create(new { error = "busy" }) };
            bool tool = RequestTool && Tiers.Count == 1;
            object message = tool
                ? new { role = "assistant", content = "", tool_calls = new[] {
                    new { id = "tool-1", type = "function", function = new { name = "todo_list", arguments = "{}" } } } }
                : new { role = "assistant", content = "Final answer" };
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    id = "fixture-" + Tiers.Count,
                    service_tier = Tiers.Last() ?? "default",
                    choices = new[] { new { index = 0, message, finish_reason = tool ? "tool_calls" : "stop" } },
                    usage = new { prompt_tokens = 13, completion_tokens = 5, total_tokens = 18 }
                })
            };
        }
    }

    private static TurnCallbacks FastCalls(FastSelection speed) =>
        new(Approve: Allow) { Fast = speed, OfferFallbacks = true };

    [Theory]
    [InlineData("", null)]
    [InlineData(" STATUS ", null)]
    [InlineData("normal", FastMode.Normal)]
    [InlineData("off", FastMode.Normal)]
    [InlineData("ON", FastMode.Fast)]
    [InlineData("priority", FastMode.Fast)]
    [InlineData("fast", FastMode.Fast)]
    [InlineData("ultra", FastMode.Ultrafast)]
    [InlineData("AUTO", FastMode.Auto)]
    [InlineData("Cold", FastMode.Cold)]
    public void FastModeAliasesHaveOneMeaning(string input, FastMode? mode)
    {
        Assert.Contains("fast", AgentHost.ReservedBundleCommands);
        Assert.Equal(mode, FastCommand.Parse(input));
        if (mode.HasValue) Assert.Equal(mode, FastCommand.Parse(FastCommand.Word(mode.Value)));
    }

    [Theory]
    [InlineData("--global")]
    [InlineData("fast --global")]
    [InlineData("default\nfast")]
    [InlineData("fast now")]
    [InlineData("maybe")]
    public void FastModeRefusesMalformedOrUnattendedWords(string input) =>
        Assert.Throws<ArgumentException>(() => FastCommand.Parse(input));

    [Theory]
    [InlineData(FastMode.Fast, "priority", "priority")]
    [InlineData(FastMode.Ultrafast, "ultrafast", "ultrafast")]
    [InlineData(FastMode.Auto, "priority", "priority")]
    [InlineData(FastMode.Cold, "priority", null)]
    public async Task FastModeIsEphemeralAndUsageFollowsEachActualRequest(FastMode mode, string first, string? second)
    {
        using var handler = new SpeedHttp();
        using var http = new HttpClient(handler);
        using var host = new AgentHost(new Profile(_root.FullName, "speed"), p => new HttpChatProvider(http, p));
        const string key = "test-only-speed-credential";
        host.Configure(FastOptions, key);
        var review = host.ReviewFastMode(null, "gpt-6-astra", mode);
        Assert.Contains("charges", review.Details);
        Assert.Contains("gpt-6-astra", review.Details);
        Assert.Contains("https://api.openai.com/v1/chat/completions", review.Details);
        Assert.DoesNotContain(key, JsonSerializer.Serialize(review));
        var selection = host.ConfirmFastMode(review);
        Assert.DoesNotContain(key, JsonSerializer.Serialize(selection));
        Assert.Throws<InvalidOperationException>(() => host.ConfirmFastMode(review));
        Assert.Null(selection.SessionId);
        Assert.Empty(handler.Tiers);
        var id = host.CreateInteractiveChat().Id;
        host.RememberSession(id);
        var observed = new List<TokenUsage>();
        var callbacks = FastCalls(selection) with { Usage = observed.Add };
        await host.SendAsync(id, "First", callbacks, cancellationToken: Token);
        Assert.Equal(id, selection.SessionId);
        await host.SendAsync(id, "Second", callbacks, cancellationToken: Token);
        await host.SendAsync(id, "Ordinary", cancellationToken: Token);
        Assert.Equal(new[] { first, second, null }, handler.Tiers);
        Assert.Equal(new[] { first, second ?? "normal" }, observed.Select(x => x.Tier?.Requested));
        var report = host.Store.Usage();
        Assert.Equal(3, report.Requests);
        Assert.Equal(2, report.ServiceTiers.Sum(x => x.Requests));
        Assert.Equal(new(39, 15), report.Totals);
        Assert.Equal(0, report.UnknownUsageRequests);
        Assert.Empty(host.Store.Usage(countsOnly: true).ServiceTiers);
        Assert.DoesNotContain("fastWindow", JsonSerializer.Serialize(host.Profile.Load(), JsonSerializerOptions.Web));
    }

    [Fact]
    public async Task FastModeApprovalWaitAndToolRoundsSpendTheSameWindow()
    {
        var clock = new SpeedTime();
        using var handler = new SpeedHttp { RequestTool = true, Received = _ => clock.Advance(61) };
        using var http = new HttpClient(handler);
        using var host = new AgentHost(new Profile(_root.FullName, "bounded"), p => new HttpChatProvider(http, p))
            { SpeedClock = clock };
        host.Configure(FastOptions with { Access = AccessMode.ReadOnly });
        var id = host.CreateInteractiveChat().Id;
        var selection = host.ConfirmFastMode(host.ReviewFastMode(id, null, FastMode.Auto));
        var response = await host.SendAsync(id, "Check progress", FastCalls(selection), cancellationToken: Token);
        Assert.Equal("Final answer", response.Content);
        Assert.Equal(new string?[] { "priority", null }, handler.Tiers);
        Assert.Equal(2, host.Store.Usage().ServiceTiers.Count);
        Assert.Equal(2, host.Store.Usage().Requests);
        Assert.Single(host.Store.Messages(id), m => m.Role == "tool");
    }

    [Fact]
    public async Task FastModeRejectingRouteCannotFallbackRetryOrOfferAnotherProvider()
    {
        using var handler = new SpeedHttp { Reject = true };
        using var http = new HttpClient(handler);
        using var host = new AgentHost(new Profile(_root.FullName, "reject"), p => new HttpChatProvider(http, p));
        host.Configure(FastOptions);
        var id = host.CreateInteractiveChat().Id;
        var speed = host.ConfirmFastMode(host.ReviewFastMode(id, null, FastMode.Fast));
        int approvals = 0;
        var input = FastCalls(speed) with { Approve = (_, _) => { approvals++; return Task.FromResult(true); } };
        await Assert.ThrowsAnyAsync<HttpRequestException>(() =>
            host.SendAsync(id, "One request only", input, cancellationToken: Token));
        Assert.Equal("priority", Assert.Single(handler.Tiers));
        Assert.Equal(0, approvals);
        Assert.Equal(1, host.Store.Usage().UnknownUsageRequests);
    }

    [Theory]
    [InlineData("credential")]
    [InlineData("route")]
    [InlineData("model")]
    [InlineData("archive")]
    [InlineData("peer")]
    [InlineData("history")]
    [InlineData("paused")]
    public void FastModeReviewCannotMoveWhenTheReviewedStateChanges(string change)
    {
        _host.Configure(FastOptions, "original-speed-key");
        var id = _host.CreateInteractiveChat().Id;
        var review = _host.ReviewFastMode(id, null, FastMode.Fast);
        switch (change)
        {
            case "credential": _host.ConfigureTemporary(_host.Settings, "changed-speed-key"); break;
            case "route": _host.Configure(FastOptions with { Protocol = ProviderKind.Responses }); break;
            case "model": _host.ChooseChatModel(_host.ReviewProvider(id), "gpt-5.4"); break;
            case "archive": _host.ArchiveChat(id, true); break;
            case "peer":
                using (var other = new AgentHost(_profile, _ => _provider))
                    other.Configure(FastOptions with { Model = "gpt-5.4" });
                break;
            case "history": _host.Store.Append(id, new("user", "Peer text")); break;
            case "paused": _host.Pause.Engage("Later"); break;
        }
        var error = Record.Exception(() => _host.ConfirmFastMode(review));
        Assert.True(error is InvalidOperationException or KeyNotFoundException, error?.ToString());
        Assert.Empty(_provider.Requests);
    }

    [Theory]
    [InlineData("credential")]
    [InlineData("host")]
    [InlineData("session")]
    [InlineData("workspace-only")]
    [InlineData("unattended")]
    [InlineData("no-approval")]
    [InlineData("model")]
    [InlineData("slash")]
    [InlineData("attachment")]
    [InlineData("reference")]
    public async Task FastModeRejectsNonDirectOrChangedAdmissionsBeforeCommitting(string change)
    {
        _host.Configure(FastOptions, "original-speed-key");
        var id = _host.CreateInteractiveChat().Id;
        var speed = _host.ConfirmFastMode(_host.ReviewFastMode(id, null, FastMode.Fast));
        var callbacks = FastCalls(speed);
        using var peer = new AgentHost(_profile, _ => _provider);
        var host = change == "host" ? peer : _host;
        if (change == "session") id = _host.CreateInteractiveChat().Id;
        if (change == "credential") _host.ConfigureTemporary(_host.Settings, "changed-speed-key");
        if (change == "no-approval") callbacks = callbacks with { Approve = null };
        var text = change switch { "slash" => "/retry", "reference" => "Read @file:readme.md", _ => "One question" };
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.SendAsync(id, text, callbacks,
            change == "attachment" ? [new("example", "text/plain", "eA==")] : null,
            cancellationToken: Token, unattended: change == "unattended", workspaceOnly: change == "workspace-only",
            modelOverride: change == "model" ? "gpt-5.4" : null));
        Assert.Empty(host.Store.Messages(id));
        Assert.Empty(_provider.Requests);
    }

    [Fact]
    public async Task FastModeCredentialChangesAtTheLastMomentCannotReachTheWire()
    {
        using var handler = new SpeedHttp();
        using var http = new HttpClient(handler);
        using var host = new AgentHost(new Profile(_root.FullName, "lastcheck"), p => new HttpChatProvider(http, p));
        host.Configure(FastOptions, "first-key");
        var id = host.CreateInteractiveChat().Id;
        var speed = host.ConfirmFastMode(host.ReviewFastMode(id, null, FastMode.Fast));
        var input = FastCalls(speed) with { Committed = _ => host.ConfigureTemporary(host.Settings, "replacement-key") };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            host.SendAsync(id, "Check again at dispatch", input, cancellationToken: Token));
        Assert.Empty(handler.Tiers);
        Assert.Empty(host.Store.Usage().ServiceTiers);
    }
}
