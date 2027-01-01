namespace Hermes.Messaging.Tests;

public sealed partial class ChatControlTests
{
    [Fact]
    public async Task Footer_is_captured_on_arrival_and_uses_the_public_alias_resolved_in_conversation_order()
    {
        using var transport = new Capture();
        using var http = new HttpClient(transport);
        var bot = await Bot(http);
        var toggle = Input("2", "!footer");
        var model = new MessagingModelSelection("fast", "sensitive-private-route-fingerprint");
        using (var ledger = new MessageLedger(Database))
        {
            var pump = new MessagePump(ledger, bot, Start, (_, _, _) => throw new InvalidOperationException());
            pump.Offer(Input("1", "before toggle"));
            pump.Offer(toggle);
            pump.Offer(Input("3", "first"));
            pump.Offer(Input("4", "/model fast"));
            pump.Offer(Input("5", "selected"));
            pump.Offer(Input("6", "/retry"));
            pump.Offer(Input("7", "other sender", sender: "34"));
            pump.Offer(Input("8", "other thread", thread: "2"));
        }
        using var reopened = new MessageLedger(Database);
        var calls = new List<string>();
        var resumed = new MessagePump(reopened, bot, Start, (_, message, _) =>
        {
            calls.Add(message.Text);
            return Task.FromResult(message.Text);
        }, control: (_, _, request, _) => Task.FromResult(request.Command switch
        {
            MessagingCommand.Model => new MessagingControlResult("model changed", Model: model),
            MessagingCommand.Retry => new MessagingControlResult("retried", SessionId: "another-session"),
            _ => throw new InvalidOperationException()
        }));
        resumed.Offer(toggle);
        resumed.Offer(Input("9", "/footer ?"));
        resumed.Offer(Input("10", "/footer bogus"));
        resumed.Offer(Input("11", "still on"));
        resumed.Offer(Input("12", "/footer off"));
        resumed.Offer(Input("13", "plain"));
        await resumed.DrainAsync(Token);
        Assert.Equal("before toggle", (await transport.Next()).Text);
        Assert.StartsWith("Reply footer is on", (await transport.Next()).Text);
        Assert.Matches(@"^first\n\nSelected model · default · \d+\.\ds$", (await transport.Next()).Text);
        Assert.Equal("model changed", (await transport.Next()).Text);
        Assert.Matches(@"^selected\n\nSelected model · fast · \d+\.\ds$", (await transport.Next()).Text);
        Assert.Matches(@"^retried\n\nSelected model · fast · \d+\.\ds$", (await transport.Next()).Text);
        Assert.Equal("other sender", (await transport.Next()).Text);
        Assert.Equal("other thread", (await transport.Next()).Text);
        Assert.StartsWith("Reply footer is on", (await transport.Next()).Text);
        Assert.StartsWith("Use /footer", (await transport.Next()).Text);
        Assert.Matches(@"^still on\n\nSelected model · fast · \d+\.\ds$", (await transport.Next()).Text);
        Assert.StartsWith("Reply footer is off", (await transport.Next()).Text);
        Assert.Equal("plain", (await transport.Next()).Text);
        Assert.Equal(["before toggle", "first", "selected", "other sender", "other thread", "still on", "plain"], calls);
        Assert.Equal("another-session", reopened.GetRoute(toggle.ScopeId));
        Assert.Equal(model, reopened.GetModel(toggle.ScopeId));
        Assert.False(transport.HasMore);
    }

    [Theory]
    [InlineData("enable", "disable")]
    [InlineData("on", "off")]
    [InlineData("true", "false")]
    [InlineData("1", "0")]
    public void Footer_switches_preserve_mute_expiry_and_support_main_aliases(string on, string off)
    {
        var original = new DeliveryPreferences(5000, false);
        var enabled = original.Decide(ChatControl.Footer, on, 1000).State;
        Assert.True(enabled.Footer);
        Assert.Equal(original, enabled.Decide(ChatControl.Footer, off, 1000).State);
        Assert.Equal(original, enabled.Decide(ChatControl.Footer, "", 1000).State);
    }

    [Fact]
    public async Task A_footer_never_decorates_control_errors_empty_replies_or_pause_refusals()
    {
        using var ledger = new MessageLedger(Database);
        using var transport = new Capture();
        using var http = new HttpClient(transport);
        var pump = new MessagePump(ledger, await Bot(http), Start, (_, message, _) => Task.FromResult(message.Text switch
        {
            "paused" => MessagingHost.PausedReply,
            "empty" => "",
            _ => throw new InvalidOperationException("private exception")
        }), control: (_, _, _, _) => Task.FromResult(new MessagingControlResult("No text to retry.")));
        int id = 0;
        foreach (var text in new[] { "/footer on", "/retry", "empty", "paused", "throw", "/status" })
            pump.Offer(Input((++id).ToString(), text));
        await pump.DrainAsync(Token);
        Assert.StartsWith("Reply footer is on", (await transport.Next()).Text);
        Assert.Equal("No text to retry.", (await transport.Next()).Text);
        Assert.Equal("The model returned an empty reply.", (await transport.Next()).Text);
        Assert.Equal(MessagingHost.PausedReply, (await transport.Next()).Text);
        Assert.Equal("I couldn't complete this turn. Try again or use /new to start a fresh chat.", (await transport.Next()).Text);
        Assert.Equal("Connected to your current chat.", (await transport.Next()).Text);
    }

    [Fact]
    public async Task Pause_permits_preference_reads_and_refuses_mutations_without_reviving_muted_work()
    {
        using var ledger = new MessageLedger(Database);
        using var transport = new Capture();
        using var http = new HttpClient(transport);
        bool paused = false;
        var calls = new List<string>();
        var pump = new MessagePump(ledger, await Bot(http), Start, (_, message, _) =>
        {
            calls.Add(message.Text);
            return Task.FromResult(message.Text);
        }, control: (_, _, _, _) => throw new InvalidOperationException(), isPaused: () => paused);
        pump.Offer(Input("1", "/mute on"));
        paused = true;
        pump.Offer(Input("2", "/unmute"));
        pump.Offer(Input("3", "/footer on"));
        pump.Offer(Input("4", "/whoami"));
        pump.Offer(Input("5", "/mute ?"));
        pump.Offer(Input("6", "/footer status"));
        pump.Offer(Input("7", "ordinary message"));
        pump.Offer(Input("8", "/retry"));
        pump.Offer(Input("9", "/start"));
        await pump.DrainAsync(Token);
        Assert.StartsWith("Muted", (await transport.Next()).Text);
        Assert.Equal(MessagingHost.PausedReply, (await transport.Next()).Text);
        Assert.Equal(MessagingHost.PausedReply, (await transport.Next()).Text);
        string identity = (await transport.Next()).Text;
        Assert.Contains("paused", identity);
        Assert.Contains("/mute status", identity);
        Assert.DoesNotContain("/retry", identity);
        Assert.StartsWith("Muted", (await transport.Next()).Text);
        Assert.StartsWith("Reply footer is off", (await transport.Next()).Text);
        Assert.Equal(MessagingHost.PausedReply, (await transport.Next()).Text);
        Assert.False(transport.HasMore);
        paused = false;
        pump.Offer(Input("10", "still muted"));
        pump.Offer(Input("11", "/unmute"));
        pump.Offer(Input("12", "fresh"));
        await pump.DrainAsync(Token);
        Assert.StartsWith("Unmuted", (await transport.Next()).Text);
        Assert.Equal("fresh", (await transport.Next()).Text);
        Assert.Equal(["fresh"], calls);
        Assert.False(transport.HasMore);
    }
}
