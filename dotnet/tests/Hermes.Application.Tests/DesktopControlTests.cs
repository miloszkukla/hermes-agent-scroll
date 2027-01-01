using Hermes.Core;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Fact]
    public async Task SettingsPinIsExclusiveProtectsDiskAndAllowsConversationNavigation()
    {
        var current = _host.Settings;
        string secret = Guid.NewGuid().ToString();
        _host.ConfigureTemporary(current, secret);
        var conflict = Assert.Throws<InvalidOperationException>(() => _host.PinApiSettings(current, [secret]));
        Assert.DoesNotContain(secret, conflict.Message);
        var alternate = current with { Model = "other" };
        Assert.Throws<InvalidOperationException>(() => _host.PinApiSettings(alternate, ["api"]));
        var pin = _host.PinApiSettings(current, ["api"]);
        var id = _host.CreateChat().Id;
        _host.RememberSession(id);
        Assert.Throws<InvalidOperationException>(() => _host.Configure(alternate));
        Assert.Throws<InvalidOperationException>(() => _host.ConfigureTemporary(current, "another"));
        Assert.Throws<InvalidOperationException>(() => _host.PinApiSettings(current, ["other-key"]));
        Assert.Equal("local", _profile.Load().Model);
        Assert.Equal(id, _profile.Load().LastSession);
        pin.Dispose();
        using (var second = _host.PinApiSettings(current, ["api"]))
        {
            pin.Dispose();
            Assert.Throws<InvalidOperationException>(() => _host.Configure(alternate));
            await _host.SendAsync(id, "Hello", cancellationToken: Token);
            Assert.Equal(secret, Assert.Single(_routes).ApiKey);
        }
        _host.Configure(alternate);
        Assert.Equal("other", _profile.Load().Model);
    }

    [Fact]
    public async Task SettingsPinChecksEnvironmentCredentialsAgainBeforeInference()
    {
        string variable = "HERMES_TEST_PIN_" + Guid.NewGuid().ToString("N");
        _host.Configure(_host.Settings with { KeyVariable = variable });
        Environment.SetEnvironmentVariable(variable, "inference");
        try
        {
            using var pin = _host.PinApiSettings(_host.Settings, ["reserved-webhook"]);
            Environment.SetEnvironmentVariable(variable, "reserved-webhook");
            var id = _host.CreateChat().Id;
            await Assert.ThrowsAsync<InvalidOperationException>(() => _host.SendAsync(id, "Hello", cancellationToken: Token));
            Assert.Empty(_routes);
            Assert.Empty(_host.Store.Messages(id));
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
    }

    [Theory]
    [InlineData("focus_pane", """{"pane":"terminal"}""", "terminal")]
    [InlineData("desktop_preview", """{"action":"open","url":"docs/notes.md"}""", "open")]
    [InlineData("set_theme", """{"mode":"light","accent":"#7611A6"}""", "apply")]
    [InlineData("set_theme", """{"picker":"accent"}""", "picker")]
    public async Task DesktopActionsAreBoundToOneSessionAndRequireFreshApproval(string tool, string args, string action)
    {
        var chat = _host.CreateChat(workspace: _workspace);
        var invoked = new List<DesktopRequest>();
        var decisions = new List<ApprovalRequest>();
        var callbacks = new TurnCallbacks(Approve: (request, _) =>
        {
            decisions.Add(request);
            return Task.FromResult(decisions.Count == 2);
        })
        {
            Desktop = (request, _) =>
            {
                invoked.Add(request);
                return Task.FromResult(new ToolResult("Confirmed."));
            }
        };
        RequestTool(tool, args);
        Assert.DoesNotContain(await _host.DescribeToolsAsync(_workspace, Token), d => d.Name == tool);
        Assert.Contains(await _host.DescribeToolsAsync(_workspace, Token, canUseDesktop: true), d => d.Name == tool);
        await _host.SendAsync(chat.Id, "first", callbacks, cancellationToken: Token);
        Assert.Equal(args, Assert.Single(decisions).Details);
        Assert.Empty(invoked);
        await _host.SendAsync(chat.Id, "second", callbacks, cancellationToken: Token);
        var invokedOnce = Assert.Single(invoked);
        Assert.Equal(chat.Id, invokedOnce.SessionId);
        Assert.Equal(action, invokedOnce.Action);
        Assert.Equal(tool, invokedOnce.Tool);
        Assert.Equal("Confirmed.", _host.Store.Messages(chat.Id)[^2].Content);
    }

    [Theory]
    [InlineData("focus_pane", """{"pane":"terminal","command":"echo not-permitted"}""")]
    [InlineData("focus_pane", """{"pane":"other"}""")]
    [InlineData("desktop_preview", """{"action":"open","url":"../parent"}""")]
    [InlineData("desktop_preview", """{"action":"open","url":"https://example.org"}""")]
    [InlineData("desktop_preview", """{"action":"open","url":"c:\\somewhere"}""")]
    [InlineData("desktop_preview", """{"action":"open","url":"/tmp/path"}""")]
    [InlineData("desktop_preview", """{"action":"open","url":"docs/\u202e.md"}""")]
    [InlineData("desktop_preview", """{"action":"open","url":"docs/notes.md","url":"x"}""")]
    [InlineData("set_theme", """{"accent":"url(invalid)"}""")]
    [InlineData("set_theme", """{"skin":"invalid"}""")]
    [InlineData("set_theme", """{"mode":"dark","picker":"accent"}""")]
    public async Task InvalidDesktopRequestsAreRejectedBeforeAnOperatorPrompt(string tool, string args)
    {
        RequestTool(tool, args);
        var session = _host.CreateChat(workspace: _workspace);
        bool prompted = false;
        var callbacks = new TurnCallbacks(Approve: (_, _) => Task.FromResult(prompted = true))
        {
            Desktop = (_, _) => { prompted = true; return Task.FromResult(new ToolResult("Unexpected")); }
        };
        await _host.SendAsync(session.Id, "Open", callbacks, cancellationToken: Token);
        Assert.False(prompted);
        Assert.True(_host.Store.Messages(session.Id)[^2].IsError);
    }

    [Fact]
    public async Task RestrictedSessionsCannotAdvertiseOrExecuteDesktopActions()
    {
        RequestTool("set_theme", """{"mode":"light"}""");
        bool invoked = false;
        var callbacks = new TurnCallbacks(Approve: Allow)
        {
            Desktop = (_, _) => { invoked = true; return Task.FromResult(new ToolResult("Unexpected")); }
        };
        foreach (var mode in new[] { AccessMode.Chat, AccessMode.ReadOnly, AccessMode.Ask })
        {
            _host.Configure(_host.Settings with
            {
                Access = mode, DisabledToolsets = mode == AccessMode.Ask ? Toolset.Desktop : Toolset.None
            });
            var session = _host.CreateChat(workspace: _workspace);
            await _host.SendAsync(session.Id, "Hello", callbacks, cancellationToken: Token);
        }
        _host.Configure(_host.Settings with { DisabledToolsets = Toolset.None });
        await _host.SendAsync(_host.CreateChat().Id, "Background", callbacks, unattended: true, cancellationToken: Token);
        await _host.SendAsync(_host.CreateChat().Id, "API", callbacks, workspaceOnly: true, cancellationToken: Token);
        Assert.All(_provider.Requests, r => Assert.DoesNotContain("set_theme", r.Tools));
        Assert.False(invoked);
    }

    [Fact]
    public async Task ManualCompressionRecordsSeparateModelUsageWithoutExposingSecrets()
    {
        var chat = _host.CreateChat();
        _host.Configure(_host.Settings with { ContextWindow = 18000, OutputTokens = 1300 }, "opaque-marker-1234567");
        var history = Enumerable.Range(1, 80).SelectMany(index => new[]
        {
            new ChatMessage("user", $"Question {index} opaque-marker-1234567 " + new string('x', 240)),
            new ChatMessage("assistant", new string('y', 350))
        }).ToArray();
        _host.Store.AppendBatch(chat.Id, history);
        var seen = new List<TokenUsage>();
        var compressed = await _host.CompressAsync(chat.Id, "Remember the build", Token, "summarizer", seen.Add);
        Assert.True(compressed.Changed);
        Assert.Equal(new TokenUsage(15, 5), Assert.Single(seen));
        var request = Assert.Single(_provider.Requests);
        Assert.Empty(request.Tools);
        Assert.DoesNotContain("opaque-marker-1234567", request.Messages[0].Content);
        Assert.Contains("Remember the build", request.Messages[0].Content);
        Assert.Equal("summarizer", Assert.Single(_host.Store.Usage().Models).Model);
        Assert.Equal("local", _host.Store.Get(chat.Id)!.Model);
        Assert.Equal(history.Length, _host.Store.Messages(chat.Id).Count);
    }
}
