using System.Net;
using Hermes.Application;
using Hermes.Portal;
using Hermes.Portal.Tests;

namespace Hermes.Cli.Tests;

public sealed class TerminalBillingTests
{
    private const string State = "https://portal.nousresearch.com/api/billing/state";
    private const string Plan = "https://portal.nousresearch.com/api/billing/subscription";
    private const string Refusal = "Type /billing at the idle prompt";
    private const string Identity = "billing-private@untrusted.invalid";

    private static Handler Account() => new((n, call, _) => Task.FromResult(n switch
    {
        1 => Fixture.Device(),
        2 => Fixture.Grant(),
        _ when call.Url == State => Fixture.Reply(new { balanceUsd = "0", paymentMethod = new { email = Identity } }),
        _ when call.Url == Plan => Fixture.Reply(new { current = new { tierId = Identity, tierName = "Plus" } }),
        _ => throw new InvalidOperationException()
    }));

    private static async Task<CliResult> Run(CliFixture f, Handler auth, string lines, params string[] args)
    {
        using var source = new StringReader(lines);
        using var output = new StringWriter();
        using var diagnostics = new StringWriter();
        var inference = Fixture.Models();
        var app = new CliApplication(source, output, diagnostics, true, f.CreateProvider, () => new NousPortal(auth, inference));
        int code = await app.RunAsync(["--home", f.Root, "chat", "--portal", "--model", "stored-model", .. args], f.Token);
        Assert.Empty(inference.Requests);
        Assert.Empty(f.Requests);
        var shown = output + diagnostics.ToString();
        foreach (var secret in new[] { Identity, Fixture.PrivateCode, Fixture.Access, Fixture.Refresh })
            Assert.DoesNotContain(secret, shown);
        return new(code, output.ToString(), diagnostics.ToString());
    }

    [Theory]
    [InlineData("/billing", State, "Balance • $0", "Current plan")]
    [InlineData("/BILLING PLAN", Plan, "Current plan • Plus", "Balance •")]
    public async Task PrivateAttendedCommandReadsExactlyOneViewAndLeavesNoChat(string command, string url,
        string shown, string absent)
    {
        using var f = new CliFixture();
        var before = f.Profile.Load();
        var auth = Account();
        var result = await Run(f, auth, command + "\n/quit\n");
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains(shown, result.Out);
        Assert.DoesNotContain(absent, result.Out);
        Assert.Contains("read-only", result.Out);
        Assert.DoesNotContain(shown, result.Error);
        Assert.Equal(3, auth.Requests.Count);
        Assert.Equal(url, Assert.Single(auth.Requests, c => c.Method == "GET").Url);
        Assert.Equal(before, f.Profile.Load());
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(host.Store.List());
    }

    [Fact]
    public async Task MissingSignInDoesNotOpenAnyDeviceFlowOrCallAConfiguredProvider()
    {
        using var f = new CliFixture();
        var auth = Account();
        using var source = new StringReader("/billing\n/billing plan\n/quit\n");
        using var output = new StringWriter();
        using var diagnostics = new StringWriter();
        var app = new CliApplication(source, output, diagnostics, true, f.CreateProvider, () => new NousPortal(auth, Fixture.Models()));
        Assert.Equal(0, await app.RunAsync(["--home", f.Root, "chat"], f.Token));
        Assert.Contains("existing Nous sign-in", diagnostics.ToString());
        Assert.Empty(auth.Requests);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ForbiddenReadOnlyShowsStaticExplanationAndNeverUpgradesTheGrant()
    {
        using var f = new CliFixture();
        var auth = new Handler((n, _, _) => Task.FromResult(n switch
        {
            1 => Fixture.Device(), 2 => Fixture.Grant(), _ => Fixture.Error("insufficient_scope", HttpStatusCode.Forbidden)
        }));
        var result = await Run(f, auth, "/billing\n/quit\n");
        Assert.Contains("does not allow this billing read", result.Error);
        Assert.DoesNotContain("insufficient_scope", result.Out + result.Error);
        Assert.Equal(3, auth.Requests.Count);
    }

    [Fact]
    public async Task PaymentWordsAndMalformedPlanDoNotMakeAccountRequests()
    {
        using var f = new CliFixture();
        var auth = Account();
        var result = await Run(f, auth, "/billing upgrade\n/billing topup\n/billing plan extra\n/billing charge\n/quit\n", "--yes");
        Assert.Equal(4, result.Error.Split("Payments, top-ups and plan changes are unavailable").Length - 1);
        Assert.Equal(2, auth.Requests.Count);
    }

    [Theory]
    [InlineData("/billing")]
    [InlineData("/BILLING PLAN")]
    [InlineData("/q add /billing plan")]
    [InlineData("/steer /billing")]
    public async Task OnlyAnAttendedIdleLineCanInitiateARead(string line)
    {
        using var f = new CliFixture();
        var auth = Account();
        Assert.True(TerminalEditor.IsPrivateCommand(line));
        Assert.NotEqual(0, (await Run(f, auth, "", "-z", line)).Code);
        Assert.Empty(auth.Requests);
        Assert.NotEqual(0, (await f.RunWith(line + "\n", false, "batch")).Code);
        var run = await f.RunWith(line + "\n/quit\n", false, "chat", "--interactive", "--yes");
        Assert.Contains(line.StartsWith("/q") || line.StartsWith("/steer") ? "Use queue controls in an interactive private local chat" : Refusal,
            run.Error);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ConnectedChatsIncludingQueueAndSteeringNeverDispatchBilling()
    {
        using var f = new CliFixture();
        var result = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat"], _ => Task.CompletedTask,
            lines: "/billing\n/billing plan\n/q /billing\n/steer /billing plan\n/exit\n");
        Assert.Equal(0, result.Code);
        Assert.Equal(4, result.Error.Split(Refusal).Length - 1);
        Assert.Empty(f.Requests);
        Assert.Contains(TerminalCatalog.BuiltIns(TerminalSurface.Private), c => c.Name == "/billing");
        Assert.DoesNotContain(TerminalCatalog.BuiltIns(TerminalSurface.Connected), c => c.Name == "/billing");
        Assert.DoesNotContain(TerminalCatalog.BuiltIns(TerminalSurface.Local), c => c.Name == "/billing");
    }

    [Fact]
    public async Task ReviewingTheBalanceKeepsQueueDraftAndChatIntactWhileRejectingReplay()
    {
        using var f = new CliFixture();
        var auth = Account();
        f.Profile.Save(f.Profile.Load() with { BaseUrl = NousPortal.InferenceBaseUrl, KeyVariable = "" });
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        string id = host.CreateChat(workspace: f.Workspace).Id;
        host.Store.Append(id, new("user", "/billing"));
        host.Store.EnqueueInput(id, "/billing plan", []);
        host.Store.SaveDraft(id, "preserve");
        var result = await Run(f, auth, "/retry\n/q drain\n/billing\n/quit\n", "-r", id);
        Assert.True(result.Error.Split(Refusal).Length == 3, result.Error);
        Assert.Contains("Balance • $0", result.Out);
        Assert.Equal(3, auth.Requests.Count);
        Assert.Equal("preserve", host.Store.Get(id)?.Draft);
        Assert.Equal("/billing plan", Assert.Single(host.Store.QueuedInputs(id)).Text);
        Assert.Equal("/billing", Assert.Single(host.Store.Messages(id)).Content);
    }
}
