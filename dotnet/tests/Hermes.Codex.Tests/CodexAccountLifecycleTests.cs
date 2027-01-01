using System.Text.Json;

namespace Hermes.Codex.Tests;

public sealed partial class CodexAccountTests
{
    [Theory]
    [InlineData("before")]
    [InlineData("started")]
    [InlineData("display")]
    [InlineData("waiting")]
    [InlineData("hung-cleanup")]
    public async Task CancellationClearsTheChallengeAndNeverWaitsIndefinitely(string phase)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var wire = new Wire(SignedOut, SignedIn());
        CodexDeviceCode? captured = null;
        if (phase == "before") stop.Cancel();
        if (phase == "started") wire.OnStart = stop.Cancel;
        if (phase == "hung-cleanup") wire.OnCancel = () => new TaskCompletionSource<JsonElement>().Task;
        wire.OnRead = () =>
        {
            stop.Cancel();
            return new TaskCompletionSource<CodexNotice>().Task;
        };
        var task = CodexAccount.LoginAsync(wire, (code, _) =>
        {
            captured = code;
            if (phase != "display") return Task.CompletedTask;
            stop.Cancel();
            return new TaskCompletionSource().Task;
        }, stop.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(8), Token));
        if (phase == "before") Assert.Empty(wire.Calls);
        else wire.AssertCanceled();
        if (phase is "before" or "started") Assert.Null(captured);
        else
        {
            Assert.NotNull(captured);
            Assert.Empty(captured.UserCode);
        }
    }

    [Fact]
    public async Task DisplayAndCancellationErrorsCannotLeakOrReplaceTheOriginalFailure()
    {
        var wire = new Wire(SignedOut)
        {
            OnCancel = () => throw new InvalidOperationException(Marker)
        };
        CodexDeviceCode? captured = null;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => CodexAccount.LoginAsync(wire, (code, _) =>
        {
            captured = code;
            throw new InvalidOperationException(Marker + code.UserCode);
        }, Token));
        Assert.NotNull(captured);
        Assert.Empty(captured.UserCode);
        wire.AssertCanceled();
        Assert.DoesNotContain(Sample, error.ToString());
        Assert.DoesNotContain(Marker, error.ToString());
        Assert.Null(error.InnerException);
    }

    [Theory]
    [InlineData(Read)]
    [InlineData(Start)]
    [InlineData(Logout)]
    public async Task TransportMessagesArePrivate(string stage)
    {
        var wire = new Wire(stage == Logout ? SignedIn() : SignedOut) { ThrowAt = stage };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => stage switch
        {
            Read => CodexAccount.ReadAsync(wire, Token),
            Logout => CodexAccount.LogoutAsync(wire, Token),
            _ => CodexAccount.LoginAsync(wire, Show, Token)
        });
        Assert.DoesNotContain(Marker, error.ToString());
        Assert.Null(error.InnerException);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LogoutOnlyTargetsLocalChatGptAndRequiresASecondRead(bool subjectKnown)
    {
        var wire = new Wire(SignedIn(subjectKnown ? "fixture" : null), SignedOut);
        wire.OnLogout = () => wire.Event("account/updated", new { authMode = (string?)null, planType = (string?)null });
        await CodexAccount.LogoutAsync(wire, Token);
        Assert.Equal([Read, Logout, Read], wire.Methods);
        Assert.Empty(wire.Calls[1].Parameters.EnumerateObject());
    }

    [Fact]
    public async Task LogoutDoesNotClearOtherAuthTypesNorClaimAnUnconfirmedSignOut()
    {
        var inactive = new Wire(SignedOut);
        await CodexAccount.LogoutAsync(inactive, Token);
        Assert.Equal([Read], inactive.Methods);
        var other = new Wire(new { account = new { type = "apiKey" }, requiresOpenaiAuth = true });
        await Assert.ThrowsAsync<InvalidOperationException>(() => CodexAccount.LogoutAsync(other, Token));
        Assert.Equal([Read], other.Methods);
        var unchanged = new Wire(SignedIn(), SignedIn());
        await Assert.ThrowsAsync<InvalidOperationException>(() => CodexAccount.LogoutAsync(unchanged, Token));
        Assert.Equal([Read, Logout, Read], unchanged.Methods);
        var invalid = new Wire(SignedIn(), SignedOut) { LogoutResult = false };
        await Assert.ThrowsAsync<InvalidOperationException>(() => CodexAccount.LogoutAsync(invalid, Token));
        Assert.Equal([Read, Logout], invalid.Methods);
        var racing = new Wire(SignedIn(), SignedOut);
        racing.OnLogout = () => racing.Event("account/updated", new { authMode = "chatgpt" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => CodexAccount.LogoutAsync(racing, Token));
    }

    [Fact]
    public void ChatAllowsOnlyRoutingReadinessAndRateMetadata()
    {
        static bool Allows(string method, object data) =>
            CodexAccount.IsChatNotice(new(method, JsonSerializer.SerializeToElement(data)));
        const string update = "account/updated";
        Assert.True(Allows(update, new { authMode = "chatgpt", reason = "workspaceRoutingReady" }));
        Assert.True(Allows("account/rateLimits/updated", new { rateLimits = new { } }));
        Assert.False(Allows(update, new { authMode = "chatgpt" }));
        Assert.False(Allows(update, new { authMode = "apikey", reason = "workspaceRoutingReady" }));
        Assert.False(Allows(update, new { authMode = (string?)null }));
        Assert.False(Allows(update, new { authMode = "chatgpt", reason = "unknown" }));
        Assert.False(Allows("account/rateLimits/updated", new { }));
        Assert.False(Allows(End, new { success = true }));
    }
}
