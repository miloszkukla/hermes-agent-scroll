using Hermes.Core;
using static Hermes.Cli.Tests.CodexTerminalFixture;

namespace Hermes.Cli.Tests;

public sealed class CodexCommandsTests
{
    [Theory]
    [InlineData("login", true)]
    [InlineData("logout", false)]
    [InlineData("status", true)]
    public async Task AccountActionsNeedFreshConsentAndKeepTheTemporaryScreenPrivate(string action, bool signedIn)
    {
        using var fixture = new CodexTerminalFixture();
        fixture.Buffer("yes\rstale-answer\r");
        var result = await fixture.ActionAsync(action);
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal(1, fixture.Accepted);
        Assert.True(fixture.ApprovalVisible);
        Assert.Equal(action == "login", fixture.CodeVisible);
        Assert.True(fixture.Cleared);
        Assert.Equal(signedIn ? "Codex is signed in for this profile." : "Codex is signed out for this profile.", result.Out.Trim());
        Assert.Empty(fixture.Sent);
        Assert.False(fixture.Fallback);
        if (action != "login") Assert.Null(fixture.SavedDisplay);
        NoSensitiveOutput(result);
        var token = TestContext.Current.CancellationToken;
        await Assert.ThrowsAnyAsync<Exception>(() => fixture.SavedReview!(Request, token));
        if (fixture.SavedDisplay != null)
            await Assert.ThrowsAnyAsync<Exception>(() => fixture.SavedDisplay(CodexTerminalFixture.Code, token));
        Assert.Equal(1, fixture.Reviews);
        Assert.Equal(action == "login" ? 1 : 0, fixture.DeviceScreens);
    }

    [Theory]
    [InlineData("login", "yes")]
    [InlineData("logout", "y")]
    [InlineData("status", "CODEX")]
    [InlineData("chat", "paste")]
    [InlineData("chat", "")]
    public async Task ImplicitOrPastedAnswersNeverAuthorizeAnAction(string action, string input)
    {
        using var fixture = new CodexTerminalFixture { Answer = input };
        var result = await fixture.ActionAsync(action);
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("declined", result.Error);
        Assert.Equal(1, fixture.Reviews);
        Assert.Equal(0, fixture.Accepted);
        Assert.True(fixture.Cleared);
        Assert.Equal(0, fixture.DeviceScreens);
        Assert.Empty(result.Out);
        Assert.Empty(fixture.Sent);
        NoSensitiveOutput(result);
    }

    [Theory]
    [InlineData("redirected")]
    [InlineData("background")]
    [InlineData("lost-on-confirm")]
    [InlineData("lost-on-display")]
    [InlineData("unsafe-review")]
    [InlineData("missing-review")]
    [InlineData("repeat-challenge")]
    [InlineData("wrong-host")]
    [InlineData("invalid-code")]
    [InlineData("failed-login")]
    public async Task FailuresDoNotExposeDeviceCodesOrRawErrors(string problem)
    {
        using var fixture = new CodexTerminalFixture
        {
            Foreground = problem != "background",
            LoseForegroundOnDecision = problem == "lost-on-confirm",
            LoseForegroundOnDisplay = problem == "lost-on-display",
            UnsafeReview = problem == "unsafe-review",
            SkipReview = problem == "missing-review",
            DuplicateDisplay = problem == "repeat-challenge",
            InvalidUrl = problem == "wrong-host" ? VerificationUrl + "?untrusted" : null,
            InvalidCode = problem == "invalid-code" ? "TEXT-\u001b[0m" : null,
            Fail = problem == "failed-login"
        };
        var result = await fixture.ActionAsync("login", attended: problem != "redirected");
        Assert.NotEqual(0, result.Code);
        if (problem is "redirected" or "background") Assert.Equal(0, fixture.Starts);
        if (problem is "unsafe-review" or "lost-on-confirm") Assert.Equal(0, fixture.Accepted);
        Assert.Equal(problem is "lost-on-display" or "repeat-challenge" or "failed-login" ? 1 : 0, fixture.DeviceScreens);
        Assert.True(fixture.Cleared);
        Assert.Empty(result.Out);
        NoSensitiveOutput(result);
        Assert.False(fixture.Fallback);
    }

    [Fact]
    public async Task CancelDuringDeviceLoginClearsTheDisplay()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var fixture = new CodexTerminalFixture { CancelOnDisplay = stop };
        var result = await fixture.RunAsync(["login", "--executable", Executable],
            token: stop.Token);
        Assert.Equal(130, result.Code);
        Assert.True(fixture.CodeVisible);
        Assert.True(fixture.Cleared);
        Assert.Empty(result.Out);
        NoSensitiveOutput(result);
    }

    [Theory]
    [InlineData("chat")]
    [InlineData("status", "--model", "test")]
    [InlineData("login", "startup-text")]
    [InlineData("logout", "--yes")]
    [InlineData("chat", "--model", "ok", "--query", "startup-text")]
    [InlineData("chat", "--model", "ok", "startup-text")]
    [InlineData("chat", "--model", "ok", "--query-file", "-")]
    [InlineData("chat", "--model", "ok", "--resume", "old-thread")]
    [InlineData("chat", "--model", "ok", "--continue")]
    [InlineData("chat", "--model", "ok", "--provider", "test")]
    [InlineData("chat", "--model", "ok", "--attach", "example.md")]
    [InlineData("chat", "--model", "ok", "--gateway")]
    [InlineData("chat", "--model", "ok", "--allow-all")]
    [InlineData("chat", "--model", "ok", "--interactive")]
    [InlineData("chat", "--model", "ok", "--workspace", "root")]
    [InlineData("chat", "--model", "ok", "--json")]
    [InlineData("chat", "--model", "ok", "--yes")]
    [InlineData("chat", "--model", "ok", "--portal")]
    [InlineData("chat", "--model", "bad/id")]
    [InlineData("chat", "--model", ".invalid")]
    [InlineData("chat", "--model", "space space")]
    [InlineData("chat", "--model", "sk-fake-credential-placeholder")]
    [InlineData("chat", "--model", "SK-abc")]
    [InlineData("chat", "--model", "bad\u2066id")]
    [InlineData("unsupported")]
    public async Task StartupArgumentsNeverAuthorizeImplicitWork(params string[] args)
    {
        using var fixture = new CodexTerminalFixture();
        var result = await fixture.RunAsync([.. args, "--executable", Executable], token: TestContext.Current.CancellationToken);
        Assert.Equal(2, result.Code);
        Assert.Equal(0, fixture.Starts);
        Assert.DoesNotContain("startup-text", result.Error);
        Assert.DoesNotContain("fake-credential", result.Error);
        Assert.Empty(fixture.Sent);
        Assert.False(fixture.Fallback);
    }

    [Theory]
    [InlineData("")]
    [InlineData("codex")]
    [InlineData("../codex")]
    [InlineData("/tmp/../codex")]
    [InlineData("/tmp/\u001b[2Jcodex")]
    public async Task ExecutableNeedsANonEmptyAbsolutePath(string path)
    {
        using var fixture = new CodexTerminalFixture();
        var result = await fixture.RunAsync(["status", "--executable", path], token: TestContext.Current.CancellationToken);
        Assert.Equal(2, result.Code);
        Assert.Equal(0, fixture.Starts);
        Assert.Empty(fixture.Sent);
    }

    [Fact]
    public async Task UnknownAndLiteralSlashCommandsNeverReachTheThread()
    {
        using var fixture = new CodexTerminalFixture();
        var result = await fixture.ActionAsync("chat",
            ["/help", "/stop", "/q text", "/model change", " //literal", "/quit later", "@file:notes.md",
             "first turn", "/draft", "/retry", "/image photo.png", "/login", "second turn", "/quit", "after quit"]);
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("No active turn", result.Error);
        Assert.Contains("Unsupported Codex command", result.Error);
        Assert.Equal(["first turn", "second turn"], fixture.Sent);
        Assert.Equal(1, fixture.Released);
        Assert.Equal(1, fixture.Starts);
        Assert.Contains("Answer 1", result.Out);
        Assert.Contains("Answer 2", result.Out);
        Assert.False(fixture.Fallback);
        NoSensitiveOutput(result);
    }

    [Theory]
    [InlineData("/stop")]
    [InlineData("/quit")]
    public async Task ActiveTurnHandlesOnlyControlsAndNeverQueuesMoreMessages(string command)
    {
        using var fixture = new CodexTerminalFixture { DuringReply = "/help\rignored busy text\r/q later\r" + command + "\r" };
        var result = await fixture.ActionAsync("chat", ["question", "never queued"]);
        Assert.True(result.Code == 0, result.Error);
        Assert.True(fixture.Interrupted);
        Assert.Equal(1, fixture.Released);
        Assert.Equal("question", Assert.Single(fixture.Sent));
        Assert.Contains("No Codex messages are queued", result.Error);
        Assert.DoesNotContain("ignored busy text", result.Error);
        Assert.Empty(result.Out);
        Assert.False(fixture.Fallback);
    }

    [Theory]
    [InlineData("failure")]
    [InlineData("early-completion")]
    [InlineData("provider-change")]
    [InlineData("tool")]
    [InlineData("malformed")]
    public async Task ThreadFailureEndsTheSessionWithoutReplayOrProviderFallback(string problem)
    {
        using var fixture = new CodexTerminalFixture
        {
            Fail = problem == "failure",
            Model = problem == "provider-change" ? "other" : ModelId,
            CloseOnIdle = problem == "early-completion",
            Response = problem == "tool" ? () => new("assistant", Failure, [new ToolCall("x", "test", "{}")]) :
                () => new("tool", Failure)
        };
        var result = await fixture.ActionAsync("chat", ["one", "two"]);
        Assert.Equal(1, result.Code);
        Assert.Equal(1, fixture.Released);
        Assert.Equal(1, fixture.Starts);
        Assert.Equal(problem is "provider-change" or "early-completion" ? 0 : 1, fixture.Sent.Count);
        Assert.Empty(result.Out);
        Assert.False(fixture.Fallback);
        NoSensitiveOutput(result);
    }

    [Fact]
    public void PlainTextUsesAUtf8LimitWithoutWorkspaceExpansion()
    {
        Assert.True(CliApplication.CodexText(new string('λ', 65_536)));
        Assert.False(CliApplication.CodexText(new string('λ', 65_537)));
        Assert.True(CliApplication.CodexText("valid pair \ud83d\udc1d"));
        Assert.False(CliApplication.CodexText("incomplete pair \ud83d"));
        Assert.False(CliApplication.CodexText("unreadable text \ufffd"));
        Assert.False(CliApplication.CodexText("include @folder:src/"));
        Assert.False(CliApplication.CodexText("include @file:a.cs:2-5"));
        Assert.False(CliApplication.CodexText("text \u2066hidden"));
        Assert.False(CliApplication.CodexText("sk-fake-credential-placeholder"));
        Assert.False(CliApplication.CodexText("\t//test"));
    }

    private static void NoSensitiveOutput(CliResult result)
    {
        bool exposed = (result.Error + result.Out).Contains(CodexTerminalFixture.Code.UserCode, StringComparison.Ordinal);
        Assert.False(exposed);
        Assert.DoesNotContain(VerificationUrl, result.Error + result.Out);
        Assert.DoesNotContain("Type CODEX", result.Error + result.Out);
        Assert.DoesNotContain(Failure, result.Error + result.Out);
    }
}
