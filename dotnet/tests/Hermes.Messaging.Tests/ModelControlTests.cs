using System.Text.Json;

namespace Hermes.Messaging.Tests;

public sealed partial class ChatControlTests
{
    private static MessagingModels Models(string? configuration, string profile = "bridge",
        string url = "https://provider.test/v1", string protocol = "ChatCompletions", string variable = "EXAMPLE_KEY") =>
        MessagingModels.Load(profile, protocol, url, variable, key => key == MessagingModels.Variable ? configuration : null);

    private const string Allowed = """
        [{"profile":"bridge","alias":"fast","model":"Vendor/Small:v1"},
         {"profile":"other","alias":"fast","model":"Vendor/Other"},
         {"profile":"bridge","alias":"careful","model":"Vendor/Large"}]
        """;

    [Fact]
    public void ModelPermissionsAreExplicitForEachProfileAndPinnedToTheFullProviderRoute()
    {
        Assert.Empty(Models(null).Aliases);
        Assert.Empty(Models("[]").Aliases);
        Assert.Empty(Models(Allowed, profile: "Bridge").Aliases);
        var catalog = Models(Allowed);
        Assert.Equal(["careful", "fast"], catalog.Aliases);
        var selection = catalog.Select("fast")!;
        Assert.Equal("fast", selection.Alias);
        Assert.Equal(64, selection.Fingerprint.Length);
        Assert.DoesNotContain("Vendor", JsonSerializer.Serialize(selection));
        Assert.DoesNotContain("EXAMPLE_KEY", selection.ToString());
        Assert.DoesNotContain("provider.test", selection.ToString());
        Assert.Equal("Vendor/Small:v1", Models(Allowed).Resolve(selection));
        Assert.Null(Models(Allowed, profile: "other").Resolve(selection));
        Assert.Null(Models(Allowed, url: "https://other.test/v1").Resolve(selection));
        Assert.Null(Models(Allowed, protocol: "Responses").Resolve(selection));
        Assert.Null(Models(Allowed, variable: "OTHER_KEY").Resolve(selection));
        Assert.Null(Models(Allowed.Replace("Vendor/Small:v1", "Other")).Resolve(selection));
        Assert.Null(Models(null).Resolve(selection));
        Assert.Null(catalog.Resolve(selection with { Alias = "careful" }));
        Assert.Null(catalog.Select("Vendor/Small:v1"));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("{}")]
    [InlineData("""[{"profile":"bridge","alias":"fast","model":"*"}]""")]
    [InlineData("""[{"profile":"*","alias":"fast","model":"test"}]""")]
    [InlineData("""[{"profile":"bridge","alias":"fast","model":"https://example.test/v1"}]""")]
    [InlineData("""[{"profile":"bridge","alias":"fast","model":"a","provider":"test"}]""")]
    [InlineData("""[{"profile":"bridge","alias":"fast","model":"a","key":"private-marker"}]""")]
    [InlineData("""[{"profile":"bridge","alias":"fast","model":"a","model":"b"}]""")]
    [InlineData("""[{"profile":"bridge","alias":"fast","model":"a"},{"profile":"bridge","alias":"fast","model":"b"}]""")]
    [InlineData("""[{"profile":"bridge","alias":"list","model":"a"}]""")]
    [InlineData("""[{"profile":"bridge","alias":"reset","model":"a"}]""")]
    [InlineData("""[{"profile":"bridge","alias":"default","model":"a"}]""")]
    [InlineData("""[{"profile":"bridge","alias":"FAST","model":"a"}]""")]
    [InlineData("""[{"profile":"bridge","alias":"fast","model":null}]""")]
    public void InvalidModelPermissionsBlockStartupWithoutLeakingConfiguration(string configuration)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            AdapterSettings.Load(key => key == MessagingModels.Variable ? configuration : null));
        Assert.Contains("HERMES_MESSAGING_MODELS", error.Message);
        Assert.DoesNotContain("private-marker", error.ToString());
        Assert.DoesNotContain("example.test", error.ToString());
    }

    [Theory]
    [InlineData("/insights", MessagingCommand.Insights, "")]
    [InlineData("!insights --days 10", MessagingCommand.Insights, "--days 10")]
    [InlineData("/insights —days 3650", MessagingCommand.Insights, "—days 3650")]
    [InlineData("/model", MessagingCommand.Model, "")]
    [InlineData("!MODEL FAST", MessagingCommand.Model, "fast")]
    [InlineData("/model reset", MessagingCommand.Model, "reset")]
    [InlineData("/compress", MessagingCommand.Compress, "")]
    [InlineData("!compact Keep ProjectA", MessagingCommand.Compress, "Keep ProjectA")]
    [InlineData("/compress --preview", MessagingCommand.Compress, "--preview")]
    public void RouteCommandsParseWithArgumentsAndPreserveCompressionFocus(string text, MessagingCommand kind, string value)
    {
        Assert.Equal(ChatControl.Control, ChatControl.Read(Input("700", text), out var request));
        Assert.Equal(new MessagingControl(kind, value), request);
    }

    [Theory]
    [InlineData("/model --provider test")]
    [InlineData("!model alias --once")]
    [InlineData("!model vendor/model-id")]
    [InlineData("!model http://provider.test")]
    [InlineData("!model fast\nother")]
    [InlineData("/insights 0")]
    [InlineData("/insights -1")]
    [InlineData("/insights 3651")]
    [InlineData("/insights --source telegram")]
    [InlineData("/compress --aggressive")]
    [InlineData("/compress --keep 0")]
    [InlineData("/compress --keep 101")]
    [InlineData("/compress --unsupported")]
    [InlineData("/compress focus\n/new")]
    public void InvalidControlsNeverBecomePaidModelPrompts(string text)
    {
        Assert.Equal(ChatControl.Invalid, ChatControl.Read(Input("701", text), out var request));
        Assert.Null(request);
    }

    [Theory]
    [InlineData("--preview")]
    [InlineData("—preview")]
    [InlineData("--dry-run")]
    [InlineData("--dryrun")]
    public void PreviewAliasesStayLocalAndPreserveFocus(string flag)
    {
        var control = new MessagingControl(MessagingCommand.Compress, "Project A " + flag);
        var options = control.ParseCompression();
        Assert.NotNull(options);
        Assert.True(options.Preview);
        Assert.Equal("Project A", options.Focus);
    }

    [Theory]
    [InlineData("/compress --preview here 3", 3)]
    [InlineData("!compact here --dryrun", 2)]
    [InlineData("/compress --keep=5 --preview", 5)]
    public void KeepBoundarySurvivesMessagingParsing(string text, int expected)
    {
        Assert.Equal(ChatControl.Control, ChatControl.Read(Input("702", text), out var request));
        var options = request?.ParseCompression();
        Assert.NotNull(options);
        Assert.True(options.Preview);
        Assert.Equal(expected, options.KeepLast);
    }

    [Fact]
    public async Task SelectionSurvivesRestartAndIsAppliedOnlyAtDispatchUntilNewChat()
    {
        using var transport = new Capture();
        using var http = new HttpClient(transport);
        var adapter = await Bot(http);
        var select = Input("710", "/model fast");
        var selection = Models(Allowed).Select("fast")!;
        int changes = 0;
        Task<MessagingControlResult> Choose(string? id, IncomingMessage input, MessagingControl request, CancellationToken _)
        {
            changes++;
            return Task.FromResult(new MessagingControlResult("selected", Model: selection));
        }
        var seen = new List<(string, string?)>();
        Task<string> ReplyTo(string id, IncomingMessage input, CancellationToken _)
        {
            seen.Add((input.Text, input.Model?.Alias));
            return Task.FromResult("answered");
        }
        using (var ledger = new MessageLedger(Database))
        {
            var pump = new MessagePump(ledger, adapter, Start, ReplyTo, control: Choose);
            pump.Offer(select);
            pump.Offer(Input("711", "first"));
            await pump.DrainAsync(Token);
            Assert.Equal(selection, ledger.GetModel(select.ScopeId));
        }
        using var restarted = new MessageLedger(Database);
        var resumed = new MessagePump(restarted, adapter, Start, ReplyTo, control: Choose);
        resumed.Offer(select);
        resumed.Offer(Input("712", "next"));
        resumed.Offer(Input("713", "other sender", sender: "34") with { Model = selection });
        resumed.Offer(Input("714", "other chat", chat: "-101"));
        resumed.Offer(Input("715", "other thread", thread: "8"));
        resumed.Offer(Input("716", "/new"));
        resumed.Offer(Input("717", "fresh"));
        await resumed.DrainAsync(Token);
        Assert.Equal(1, changes);
        Assert.Equal([("first", "fast"), ("next", "fast"), ("other sender", null), ("other chat", null),
            ("other thread", null), ("fresh", null)], seen);
        Assert.Null(restarted.GetModel(select.ScopeId));
    }

    [Fact]
    public async Task ARevokedSenderOrStoppedModelCommandCannotCommitItsSelection()
    {
        using var ledger = new MessageLedger(Database);
        using var transport = new Capture();
        using var http = new HttpClient(transport);
        var adapter = await Bot(http);
        var request = Input("720", "/model fast");
        var choice = Models(Allowed).Select("fast");
        var pump = new MessagePump(ledger, adapter, Start, (_, _, _) => throw new InvalidOperationException(),
            control: (_, _, _, _) =>
            {
                adapter.Settings.Users.Remove("12");
                return Task.FromResult(new MessagingControlResult("stale", Model: choice));
            });
        pump.Offer(request);
        await pump.DrainAsync(Token);
        Assert.Null(ledger.GetModel(request.ScopeId));
        Assert.False(transport.HasMore);

        ledger.Enqueue(Input("721", "/model fast"));
        var cancel = ledger.Take("telegram", "500")!;
        ledger.Enqueue(Input("722", "/stop"));
        ledger.Ready(cancel.Id, "stale", model: choice);
        Assert.Null(ledger.GetModel(request.ScopeId));
        Assert.Equal(ChatControl.Stopped, ledger.Take("telegram", "500")!.Reply);
    }
}
