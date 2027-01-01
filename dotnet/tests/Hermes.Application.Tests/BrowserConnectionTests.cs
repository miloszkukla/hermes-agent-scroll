using System.Net;
using System.Text;
using System.Text.Json;
using Hermes.Core;
using Hermes.Tools;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private const string ReaderKey = "SYNTHETIC_READER_CREDENTIAL";
    private const string GuideUrl = "https://docs.example.org/guide";
    private const string ReaderConfig = """{"enabled":true,"browser_enabled":true,"search_backend":"none"}""";

    private sealed class PageHandler(List<Uri> calls) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Headers.Authorization);
            calls.Add(request.RequestUri!);
            var text = request.RequestUri!.AbsolutePath == "/guide"
                ? $"<title>Public manual</title><p>First source page {ReaderKey}</p><a href='/next'>Continue</a>"
                : "<p>Other source page</p>";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(text, Encoding.UTF8, "text/html")
            });
        }
    }

    private void ConfigureReader()
    {
        _host.Configure(_host.Settings with
        {
            KeyVariable = "", Access = AccessMode.Ask, DisabledToolsets = Toolset.Mcp, AutoReview = false
        }, ReaderKey);
        File.WriteAllText(Path.Combine(_profile.Home, "web.json"), ReaderConfig);
    }

    private async Task<BrowserConnection> OpenReaderAsync(string? id, List<Uri> requests)
    {
        var connection = await _host.ConnectBrowserAsync(id, null, null, Allow, Token);
        Assert.NotNull(connection);
        connection.Reader.HandlerFactory = () => new PageHandler(requests);
        return connection;
    }

    private static TurnCallbacks Reading(BrowserConnection connection, ApprovalHandler review) =>
        new(Approve: Allow) { Browser = connection, ReviewSnapshot = review };

    private void RequestBrowserTool(string name = "browser_navigate", string? args = null)
    {
        var request = new ToolCall(Guid.NewGuid().ToString("N"), name, args ?? JsonSerializer.Serialize(new { url = GuideUrl }));
        _provider.Respond = (messages, _) => Task.FromResult(messages[^1].Role == "tool"
            ? new ChatMessage("assistant", "After tool") : new ChatMessage("assistant", "", [request]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BrowserConnectionCarriesOnlyApprovedPagesAcrossExplicitPrivateTurns(bool existing)
    {
        ConfigureReader();
        var id = existing ? _host.CreateInteractiveChat().Id : null;
        if (existing) await _host.SendAsync(id!, "First prompt", new(Approve: Allow), cancellationToken: Token);
        var calls = new List<Uri>();
        using var connection = await OpenReaderAsync(id, calls);
        Assert.Empty(calls);
        id ??= _host.CreateInteractiveChat().Id;
        var reviews = new List<string>();
        var callbacks = Reading(connection, (request, _) =>
        {
            Assert.Equal("browser_publish", request.ToolName);
            Assert.DoesNotContain(ReaderKey, request.Details);
            reviews.Add(request.Details);
            return Task.FromResult(true);
        });
        RequestBrowserTool();
        await _host.SendAsync(id, "Open guide", callbacks, cancellationToken: Token);
        Assert.Equal(id, connection.SessionId);
        Assert.Equal(1, connection.PageCount);
        Assert.Equal(GuideUrl, Assert.Single(calls).AbsoluteUri);
        var first = Assert.Single(reviews);
        Assert.Contains("First source page", first);
        Assert.Equal(first, _provider.Requests.Last().Messages.Last(m => m.Role == "tool").Content);
        Assert.Equal(first, _host.Store.Messages(id).Single(m => m.Role == "tool").Content);
        var link = JsonElement.Parse(first).GetProperty("links")[0].GetProperty("ref").GetString();
        RequestBrowserTool("browser_click", JsonSerializer.Serialize(new { @ref = link }));
        await _host.SendAsync(id, "Follow it", callbacks, cancellationToken: Token);
        Assert.Equal(2, connection.PageCount);
        Assert.Equal("/next", calls.Last().AbsolutePath);
        Assert.Contains("Other source page", reviews[1]);
        RequestBrowserTool("browser_back", "{}");
        await _host.SendAsync(id, "Go back", callbacks, cancellationToken: Token);
        Assert.Equal(1, connection.PageCount);
        Assert.Contains("First source page", reviews[2]);
        Assert.Equal(2, calls.Count);
        Assert.DoesNotContain(ReaderKey, connection.Status);
        Assert.DoesNotContain(GuideUrl, connection.Status);
        Assert.DoesNotContain("First source page", connection.Status);
        connection.Dispose();
        Assert.Equal(0, connection.PageCount);
        Assert.True(connection.Closed);
        RequestBrowserTool("browser_snapshot", "{}");
        await _host.SendAsync(id, "Check the ordinary browser", new(Approve: Allow), cancellationToken: Token);
        var last = _host.Store.Messages(id).Last(row => row.Role == "tool");
        Assert.True(last.IsError);
        Assert.DoesNotContain("First source page", last.Content);
        Assert.Equal(3, reviews.Count);
    }

    [Fact]
    public async Task BrowserConnectionNeverStoresOrForwardsADeniedSnapshot()
    {
        ConfigureReader();
        var id = _host.CreateInteractiveChat().Id;
        var calls = new List<Uri>();
        using var connection = await OpenReaderAsync(id, calls);
        string? preview = null;
        RequestBrowserTool();
        await _host.SendAsync(id, "Open guide", Reading(connection, (request, _) =>
        {
            preview = request.Details;
            return Task.FromResult(false);
        }), cancellationToken: Token);
        Assert.Contains("First source page", preview);
        Assert.Single(calls);
        Assert.Equal(0, connection.PageCount);
        var record = Assert.Single(_host.Store.Messages(id), m => m.Role == "tool");
        Assert.True(record.IsError);
        Assert.Equal("""{"success":false}""", record.Content);
        Assert.DoesNotContain(_provider.Requests.SelectMany(r => r.Messages), row => row.Content.Contains("First source page"));
    }

    [Theory]
    [InlineData("key")]
    [InlineData("policy")]
    [InlineData("pause")]
    [InlineData("disconnect")]
    public async Task BrowserConnectionBindsTheActualDispatchEvenAfterContextSelection(string change)
    {
        ConfigureReader();
        string id = _host.CreateInteractiveChat().Id;
        using var browser = await OpenReaderAsync(id, []);
        _provider.Respond = async (_, ct) =>
        {
            var route = _routes.Last();
            Assert.False(route.AllowRequestRetries);
            Assert.NotNull(route.BeforeRequestAsync);
            await route.BeforeRequestAsync(ct);
            switch (change)
            {
                case "key": _host.Configure(_host.Settings, "new-test-value"); break;
                case "policy": File.WriteAllText(Path.Combine(_profile.Home, "web.json"), "{}"); break;
                case "pause": _host.Pause.Engage("pause"); break;
                case "disconnect": browser.Dispose(); break;
            }
            await route.BeforeRequestAsync(ct);
            return new("assistant", "stale dispatch");
        };
        var exception = await Record.ExceptionAsync(() =>
            _host.SendAsync(id, "message", Reading(browser, Allow), cancellationToken: Token));
        Assert.True(exception is InvalidOperationException or OperationCanceledException, exception?.ToString());
        Assert.DoesNotContain(_host.Store.Messages(id), m => m.Content == "stale dispatch");
    }

    [Theory]
    [InlineData("decline")]
    [InlineData("changed-policy")]
    [InlineData("disabled")]
    [InlineData("access")]
    [InlineData("route")]
    [InlineData("history")]
    [InlineData("key")]
    [InlineData("archived")]
    public async Task BrowserConnectionReviewRejectsUnavailableOrChangedSettings(string condition)
    {
        ConfigureReader();
        var id = _host.CreateInteractiveChat().Id;
        if (condition == "disabled") _host.Configure(_host.Settings with { DisabledToolsets = Toolset.Web });
        if (condition == "access") _host.Configure(_host.Settings with { Access = AccessMode.ReadOnly });
        if (condition == "archived") _host.ArchiveChat(id, true);
        int approvals = 0;
        Task<bool> Review(ApprovalRequest request, CancellationToken token)
        {
            approvals++;
            Assert.Equal("browser_connect", request.ToolName);
            Assert.DoesNotContain(ReaderKey, request.Details);
            switch (condition)
            {
                case "changed-policy": File.WriteAllText(Path.Combine(_profile.Home, "web.json"), "{}"); break;
                case "route": _host.Configure(_host.Settings with { BaseUrl = "https://other.invalid/v1" }); break;
                case "history": _host.Store.Append(id, new("user", "other writer")); break;
                case "key": _host.Configure(_host.Settings, "replacement-value"); break;
            }
            return Task.FromResult(condition != "decline");
        }
        Task<BrowserConnection?> Connect() => _host.ConnectBrowserAsync(id, null, null, Review, Token);
        if (condition == "decline") Assert.Null(await Connect());
        else if (condition == "archived") await Assert.ThrowsAsync<KeyNotFoundException>(Connect);
        else await Assert.ThrowsAsync<InvalidOperationException>(Connect);
        Assert.Equal(condition is "disabled" or "access" or "archived" ? 0 : 1, approvals);
        Assert.Empty(_provider.Requests);
    }

    [Theory]
    [InlineData("unattended")]
    [InlineData("worker")]
    [InlineData("different-id")]
    [InlineData("different-host")]
    [InlineData("changed-policy")]
    [InlineData("changed-key")]
    [InlineData("history")]
    [InlineData("route")]
    [InlineData("missing-approval")]
    [InlineData("missing-preview")]
    [InlineData("stealth")]
    [InlineData("attachments")]
    [InlineData("reference")]
    [InlineData("model")]
    [InlineData("disconnected")]
    [InlineData("reasoning")]
    public async Task BrowserConnectionMustRemainAnExplicitDirectTurnBeforeAnyMessage(string condition)
    {
        ConfigureReader();
        var id = _host.CreateInteractiveChat().Id;
        var network = new List<Uri>();
        using var connection = await OpenReaderAsync(id, network);
        var callbacks = Reading(connection, Allow);
        using var other = new AgentHost(_profile, _ => _provider);
        var host = _host;
        string text = "New private question";
        IReadOnlyList<ChatAttachment>? attachments = null;
        switch (condition)
        {
            case "different-id": id = _host.CreateInteractiveChat().Id; break;
            case "different-host": host = other; break;
            case "changed-policy": File.WriteAllText(Path.Combine(_profile.Home, "web.json"), "{}"); break;
            case "changed-key": _host.Configure(_host.Settings, "replacement-value"); break;
            case "history": _host.Store.Append(id, new("user", "other writer")); break;
            case "route": _host.Configure(_host.Settings with { BaseUrl = "https://other.invalid/v1" }); break;
            case "missing-approval": callbacks = callbacks with { Approve = null }; break;
            case "missing-preview": callbacks = callbacks with { ReviewSnapshot = null }; break;
            case "worker": callbacks = callbacks with { WorkerScope = new() }; break;
            case "stealth": text = "/bg hidden question"; break;
            case "reference": text = "Inspect @file:readme.md"; break;
            case "attachments": attachments = [new("file.txt", "text/plain", "QQ==")]; break;
            case "disconnected": connection.Dispose(); break;
            case "reasoning":
                var review = _host.ReviewModelOptions(id, _host.Settings.Model, null, Effort());
                callbacks = callbacks with { Reasoning = _host.ConfirmModelOptions(review, true).Reasoning };
                Assert.NotNull(callbacks.Reasoning);
                break;
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.SendAsync(id, text, callbacks, attachments,
            cancellationToken: Token, unattended: condition == "unattended", modelOverride: condition == "model" ? "another" : null));
        Assert.DoesNotContain(_host.Store.Messages(id), m => m.Content == text);
        Assert.Empty(network);
        Assert.Empty(_provider.Requests);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task BrowserConnectionDisconnectAtEitherApprovalNeverDisclosesTheCapturedPage(bool publish, bool readerFirst)
    {
        ConfigureReader();
        var id = _host.CreateInteractiveChat().Id;
        var network = new List<Uri>();
        using var connection = await OpenReaderAsync(id, network);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Hold(ApprovalRequest request, CancellationToken token)
        {
            pending.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return true;
        }
        RequestBrowserTool();
        var callbacks = Reading(connection, publish ? Hold : Allow) with { Approve = publish ? Allow : Hold };
        var running = _host.SendAsync(id, "Open guide", callbacks, cancellationToken: Token);
        await pending.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        // Hold the normal two-stage disconnect between revoking the page and canceling the turn.
        if (readerFirst) connection.Reader.Dispose();
        else connection.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(10), Token));
        Assert.True(connection.Closed);
        Assert.Equal(0, connection.PageCount);
        Assert.Equal(publish ? 1 : 0, network.Count);
        Assert.DoesNotContain(_host.Store.Messages(id), row => row.Content.Contains("First source page"));
        Assert.Single(_provider.Requests);
    }
}
