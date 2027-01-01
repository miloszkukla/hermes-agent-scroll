namespace Hermes.Codex.Tests;

public sealed partial class WireTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeviceChallengeCorrelatesAcrossInterleavedNotificationsAndCancellation(bool abandon)
    {
        var token = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var pipe = new Pipe();
        await using var wire = await pipe.ConnectAsync();
        var shown = new TaskCompletionSource<CodexDeviceCode>(TaskCreationOptions.RunContinuationsAsynchronously);
        var signedOut = new { requiresOpenaiAuth = true, account = (object?)null, userId = (string?)null };
        var signedIn = new
        {
            requiresOpenaiAuth = true, userId = "fixture",
            account = new { type = "chatgpt", email = (string?)null, planType = "unknown" }
        };
        var complete = new { method = "account/login/completed", @params = new { loginId = "pending", success = true } };
        var login = CodexAccount.LoginAsync(wire, (code, _) =>
        {
            shown.TrySetResult(code);
            return Task.CompletedTask;
        }, stop.Token);

        int readId = await Expect("account/read");
        pipe.Send(new { method = "remoteControl/status/changed", @params = new { status = "disabled" } });
        pipe.Send(new { id = readId, result = signedOut });
        int startId = await Expect("account/login/start");
        if (!abandon) pipe.Send(complete);
        pipe.Send(new
        {
            id = startId,
            result = new
            {
                type = "chatgptDeviceCode", loginId = "pending",
                verificationUrl = "https://auth.openai.com/codex/device", userCode = "AAAA-0000"
            }
        });
        var code = await shown.Task.WaitAsync(Limit, token);
        if (abandon)
        {
            stop.Cancel();
            int cancelId = await Expect("account/login/cancel");
            pipe.Send(complete);
            pipe.Send(new { id = cancelId, result = new { status = "notFound" } });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => login.WaitAsync(Limit, token));
        }
        else
        {
            int verifyId = await Expect("account/read");
            pipe.Send(new { method = "account/updated", @params = new { authMode = "chatgpt" } });
            pipe.Send(new { id = verifyId, result = signedIn });
            Assert.NotNull(await login.WaitAsync(Limit, token));

            var logout = CodexAccount.LogoutAsync(wire, token);
            pipe.Send(new { id = await Expect("account/read"), result = signedIn });
            int logoutId = await Expect("account/logout");
            pipe.Send(new { method = "account/updated", @params = new { authMode = (string?)null } });
            pipe.Send(new { id = logoutId, result = new { } });
            pipe.Send(new { id = await Expect("account/read"), result = signedOut });
            await logout.WaitAsync(Limit, token);
        }
        Assert.Empty(code.UserCode);
        Assert.False(pipe.HasWrites);

        async Task<int> Expect(string method)
        {
            var request = await pipe.NextAsync();
            Assert.Equal(method, request.GetProperty("method").GetString());
            return request.GetProperty("id").GetInt32();
        }
    }
}
