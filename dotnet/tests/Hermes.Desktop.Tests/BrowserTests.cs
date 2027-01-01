using System.Net;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Hermes.Application;
using Hermes.Desktop.Views;
using Hermes.Tools;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private const string TestReaderKey = "fixture-secret-reader-key";

    private sealed class BrowserFixturePage(List<Uri> calls) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Headers.Authorization);
            calls.Add(request.RequestUri!);
            var html = $"<title>Field notes</title><p>Unpublished notes from the valley {TestReaderKey}</p><a href='/next'>Continue reading</a>";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(html, Encoding.UTF8, "text/html")
            });
        }
    }

    private static void ReaderSetup(AgentHost host)
    {
        host.Configure(host.Settings with
        {
            KeyVariable = "", Access = AccessMode.Ask, DisabledToolsets = Toolset.Mcp, AutoReview = false
        }, TestReaderKey);
        File.WriteAllText(Path.Combine(host.Profile.Home, "web.json"),
            """{"enabled":true,"browser_enabled":true,"search_backend":"none"}""");
    }

    [AvaloniaFact]
    public Task DesktopBrowserCannotChangeReasoningOrConsumeAnExistingApproval() =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "/reasoning medium";
            var selecting = window.SendAsync();
            var review = await ModalAsync(window);
            Click(review.Accept);
            await selecting;
            var choice = Assert.IsType<ReasoningSelection>(chat.Reasoning);
            chat.Draft = "/browser connect";
            await window.SendAsync();
            Assert.Contains("/reasoning reset", chat.Warning);
            Assert.Same(choice, chat.Reasoning);
            Assert.Null(chat.Browser);
            chat.Draft = "/reasoning reset";
            await window.SendAsync();
            Assert.Null(chat.Reasoning);
            var reader = await ConnectReaderAsync(window);
            chat.Draft = "/reasoning medium";
            await window.SendAsync();
            Assert.Contains("/browser disconnect", chat.Warning);
            Assert.Null(chat.Reasoning);
            Assert.Same(reader, chat.Browser);
            Assert.Null(chat.Id);
            Assert.Empty(window.Host.Store.List());
        }, ReaderSetup);

    private static async Task<BrowserConnection> ConnectReaderAsync(MainWindow window)
    {
        var chat = window.CurrentChat;
        chat.Draft = "/browser connect";
        var attaching = window.SendAsync();
        var sheet = await ModalAsync(window);
        Assert.Equal("Connect public reader · Hermes", sheet.Title);
        Assert.Equal("Deny", sheet.Cancel.Content);
        var preview = Assert.Single(sheet.Form.Children.OfType<SelectableTextBlock>()).Text;
        Assert.Contains("No existing browser", preview);
        Assert.Contains("local-model", preview);
        Assert.DoesNotContain(TestReaderKey, preview);
        Assert.Null(chat.Browser);
        Click(sheet.Accept);
        await attaching;
        Assert.Null(chat.Warning);
        Assert.True(window.Chat.DisconnectReaderButton.IsEffectivelyVisible);
        return Assert.IsType<BrowserConnection>(chat.Browser);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task DesktopBrowserSharesOnlyTheExactApprovedSnapshotAndKeepsItAcrossTurns(bool share) =>
        WithWindowAsync(async (window, provider) =>
        {
            var chat = window.CurrentChat;
            var browser = await ConnectReaderAsync(window);
            var calls = new List<Uri>();
            browser.Reader.HandlerFactory = () => new BrowserFixturePage(calls);
            Assert.Null(chat.Id);
            Assert.Empty(calls);
            Assert.Equal("", chat.Draft);
            provider.NextAction = new("browse", "browser_navigate", """{"url":"https://docs.example.org/guide"}""");
            chat.Draft = "Open the field notes";
            var reading = window.SendAsync();
            var access = await ModalAsync(window);
            Assert.Equal("Approval needed · Hermes", access.Title);
            Assert.Empty(calls);
            Click(access.Accept);
            var sheet = await ModalAsync(window);
            Assert.Equal("Review public page · Hermes", sheet.Title);
            var preview = Assert.Single(sheet.Form.Children.OfType<SelectableTextBlock>()).Text;
            Assert.Contains("Unpublished notes", preview);
            Assert.Contains("Continue reading", preview);
            Assert.DoesNotContain(TestReaderKey, preview);
            Assert.Single(calls);
            Assert.Equal(0, browser.PageCount);
            Assert.DoesNotContain(window.Host.Store.Messages(chat.Id!), m => m.Content.Contains("Unpublished notes"));
            if (share) Frame(sheet, "reader-review");
            Click(share ? sheet.Accept : sheet.Cancel);
            await reading;
            Assert.Null(chat.Warning);
            Assert.Equal(chat.Id, browser.SessionId);
            Assert.Equal(share ? 1 : 0, browser.PageCount);
            var receipt = Assert.Single(window.Host.Store.Messages(chat.Id!), m => m.Role == "tool");
            if (share)
            {
                Assert.Equal(preview, receipt.Content);
                Assert.Contains("1 of 8", chat.BrowserLabel);
                Frame(window, "reader-active");
                provider.NextAction = new("second", "browser_snapshot", "{}");
                chat.Draft = "Read it again";
                var second = window.SendAsync();
                var retained = await ModalAsync(window);
                Assert.Equal("Approval needed · Hermes", retained.Title);
                Assert.Contains("No network request", Assert.Single(retained.Form.Children.OfType<SelectableTextBlock>()).Text);
                Click(retained.Accept);
                var further = await ModalAsync(window);
                Assert.Equal("Review public page · Hermes", further.Title);
                Click(further.Cancel);
                await second;
                Assert.Equal(1, browser.PageCount);
                Assert.Single(calls);
            }
            else Assert.DoesNotContain("Unpublished notes", receipt.Content);
            chat.Draft = "Keep this draft";
            Click(window.Chat.DisconnectReaderButton);
            Assert.Equal("Keep this draft", chat.Draft);
            Assert.True(browser.Closed);
            Assert.Equal(0, browser.PageCount);
            Assert.Null(chat.Browser);
            Assert.False(window.Chat.DisconnectReaderButton.IsEffectivelyVisible);
        }, ReaderSetup);

    [AvaloniaTheory]
    [InlineData("decline")]
    [InlineData("edited")]
    [InlineData("pause")]
    [InlineData("policy")]
    public Task DesktopBrowserRejectsStaleConsentAndPreservesTheCurrentDraft(string action) =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "/browser connect";
            var attaching = window.SendAsync();
            var review = await ModalAsync(window);
            if (action == "edited") chat.Draft = "My saved changes";
            if (action == "pause") window.Host.Pause.Engage("review");
            if (action == "policy") File.WriteAllText(Path.Combine(window.Host.Profile.Home, "web.json"), "{}");
            Click(action == "decline" ? review.Cancel : review.Accept);
            await attaching;
            Assert.Equal(action == "edited" ? "My saved changes" : "/browser connect", chat.Draft);
            Assert.False(chat.Submitting);
            Assert.Null(chat.Browser);
            Assert.Null(chat.Id);
            Assert.Empty(window.Host.Store.List());
        }, ReaderSetup);

    [AvaloniaTheory]
    [InlineData("/fast on")]
    [InlineData("/busy queue")]
    [InlineData("/tools disable web")]
    [InlineData("/reload skills")]
    [InlineData("/live share")]
    [InlineData("/q add test")]
    [InlineData("/steer test")]
    [InlineData("read @file:manual.md")]
    [InlineData("/retry")]
    [InlineData("/bg test")]
    public Task DesktopBrowserKeepsUnrelatedInputsUntilExplicitDisconnect(string text) =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            var connection = await ConnectReaderAsync(window);
            chat.Draft = text;
            await window.SendAsync();
            Assert.Contains("Use /browser disconnect", chat.Warning);
            Assert.Equal(text, chat.Draft);
            Assert.Null(chat.Id);
            Assert.False(chat.HasFast);
            Assert.False(chat.HasLiveStatus);
            Assert.Same(connection, chat.Browser);
            chat.Draft = "/browser disconnect";
            await window.SendAsync();
            Assert.True(connection.Closed);
            Assert.False(chat.HasBrowser);
            Assert.Empty(window.Host.Store.List());
        }, ReaderSetup);

    [AvaloniaTheory]
    [InlineData("/q /browser connect")]
    [InlineData("/queue edit 2 /browser disconnect")]
    [InlineData("/s /browser")]
    [InlineData("/browser connect http://untrusted.invalid")]
    public Task DesktopBrowserRejectsQueuedAndAddressArguments(string input) =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = input;
            await window.SendAsync();
            Assert.Contains("/browser", chat.Warning);
            Assert.DoesNotContain("untrusted.invalid", chat.Warning);
            Assert.Equal(input, chat.Draft);
            Assert.Null(chat.Browser);
            Assert.Null(chat.Id);
        }, ReaderSetup);

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task DesktopBrowserRevokedDuringSearchOrExtractReviewStopsBeforeHttp(bool search) =>
        WithWindowAsync(async (window, provider) =>
        {
            var chat = window.CurrentChat;
            string path = Path.Combine(window.Host.Profile.Home, "web.json");
            File.WriteAllText(path, """{"enabled":true,"browser_enabled":true,"search_backend":"tavily","keyless":true}""");
            var browser = await ConnectReaderAsync(window);
            var calls = new List<Uri>();
            browser.Reader.HandlerFactory = () => new BrowserFixturePage(calls);
            provider.NextAction = search ? new("find", "web_search", """{"query":"public guide"}""")
                : new("read", "web_extract", """{"urls":["https://docs.example.org/guide"]}""");
            chat.Draft = "Find a guide";
            var reading = window.SendAsync();
            var sheet = await ModalAsync(window);
            Assert.Equal("Approval needed · Hermes", sheet.Title);
            File.WriteAllText(path, "{}");
            Click(sheet.Accept);
            await reading;
            Assert.Empty(calls);
            Assert.True(browser.Closed);
            var rows = window.Host.Store.Messages(chat.Id!);
            Assert.Equal("Find a guide", Assert.Single(rows, m => m.Role == "user").Content);
            Assert.DoesNotContain(rows, m => m.Content.Contains("Unpublished notes"));
        }, ReaderSetup);

    [AvaloniaFact]
    public Task DesktopBrowserDisconnectStopsAnActiveReplyAndReleasesTheWriter() =>
        WithWindowAsync(async (window, provider) =>
        {
            var chat = window.CurrentChat;
            var reader = await ConnectReaderAsync(window);
            chat.Draft = "Pause during the answer";
            var submitting = window.SendAsync();
            await provider.Streaming.Task.WaitAsync(Token);
            Assert.True(chat.Busy);
            Assert.False(chat.CanSteer);
            Click(window.Chat.DisconnectReaderButton);
            await submitting.WaitAsync(Token);
            Assert.True(reader.Closed);
            Assert.False(chat.Busy);
            Assert.Null(chat.Browser);
            Assert.False(window.Host.ChatInUse(chat.Id!));
            Assert.DoesNotContain(window.Host.Store.Messages(chat.Id!), m => m.Content == "Finished");
        }, ReaderSetup);

    [AvaloniaTheory]
    [InlineData(BusyInputMode.Steer, true)]
    [InlineData(BusyInputMode.Queue, true)]
    [InlineData(BusyInputMode.Interrupt, true)]
    [InlineData(BusyInputMode.Steer, false)]
    [InlineData(BusyInputMode.Queue, false)]
    [InlineData(BusyInputMode.Interrupt, false)]
    public Task DesktopBrowserAndReasoningExcludeBusyActions(BusyInputMode mode, bool reading) =>
        WithWindowAsync(async (window, provider) =>
        {
            var chat = window.CurrentChat;
            Assert.Equal(mode, window.BusyMode(chat));
            if (reading) await ConnectReaderAsync(window);
            else
            {
                chat.Draft = "/reasoning medium";
                var selecting = window.SendAsync();
                var sheet = await ModalAsync(window);
                Click(sheet.Accept);
                await selecting;
                Assert.True(chat.HasReasoning);
            }
            Assert.Equal(BusyInputMode.Default, window.BusyMode(chat));
            chat.Draft = "Pause until ready";
            var sending = window.SendAsync();
            await provider.Streaming.Task.WaitAsync(Token);
            try
            {
                await UntilAsync(() => string.IsNullOrEmpty(window.Chat.Composer.Text), "The desktop did not display the admitted turn.");
                Assert.Null(chat.BusyInput);
                Assert.False(window.Chat.BusyHint.IsVisible);
                BusyEnter(window, "Keep for later");
                Assert.True(chat.Busy);
                Assert.False(chat.Turn!.IsCancellationRequested);
                Assert.Null(chat.FollowUp);
                Assert.Empty(chat.LocalQueue);
            }
            finally { provider.Finish.TrySetResult(); }
            await sending.WaitAsync(Token);
            Assert.Equal("Keep for later", chat.Draft);
            Assert.Single(window.Host.Store.Messages(chat.Id!), row => row.Role == "user");
        }, host =>
        {
            ReaderSetup(host);
            host.BusyInput.Select(mode);
        });
}
