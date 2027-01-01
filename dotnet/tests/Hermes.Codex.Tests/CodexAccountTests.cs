using System.Text.Json;

namespace Hermes.Codex.Tests;

public sealed partial class CodexAccountTests
{
    private const string DeviceUrl = "https://auth.openai.com/codex/device";
    private const string Sample = "AAAA-0000";
    private const string Marker = "synthetic-private-diagnostic";
    private const string Correlation = "fixture-operation";
    private const string Read = "account/read";
    private const string Start = "account/login/start";
    private const string End = "account/login/completed";
    private const string Cancel = "account/login/cancel";
    private const string Logout = "account/logout";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static readonly object SignedOut = new
    {
        account = (object?)null, userId = (string?)null, workspaceRouting = (object?)null, requiresOpenaiAuth = true
    };

    private static object SignedIn(string? subject = "fixture-subject", string? workspace = null, string plan = "free") => new
    {
        account = new { type = "chatgpt", email = Marker, planType = plan, workspaceName = Marker },
        requiresOpenaiAuth = true,
        userId = subject,
        workspaceRouting = workspace == null ? null : new { chatgptAccountId = workspace }
    };

    private static object Challenge(string? url = DeviceUrl, string? code = Sample, string? id = Correlation,
        string type = "chatgptDeviceCode") => new { type, verificationUrl = url, userCode = code, loginId = id };

    private static Task Show(CodexDeviceCode code, CancellationToken token) => Task.CompletedTask;

    private sealed class Wire(params object[] states) : ICodexWire
    {
        private readonly Queue<object> _states = new(states);
        private readonly Queue<CodexNotice> _events = [];
        internal readonly List<(string Method, JsonElement Parameters)> Calls = [];
        internal object Response = Challenge();
        internal object LogoutResult = new { };
        internal Action? OnStart;
        internal Action? OnLogout;
        internal Func<Task<CodexNotice>>? OnRead;
        internal Func<Task<JsonElement>>? OnCancel;
        internal bool ActiveCancel;
        internal string? ThrowAt;
        internal IEnumerable<string> Methods => Calls.Select(row => row.Method);

        internal void Event(string name, object data) => _events.Enqueue(new(name, JsonSerializer.SerializeToElement(data)));
        internal void Success() => Event(End, new { loginId = Correlation, success = true, error = (string?)null });

        public Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token)
        {
            Calls.Add((method, JsonSerializer.SerializeToElement(parameters)));
            if (method == ThrowAt) throw new IOException(Marker);
            if (method == Start) OnStart?.Invoke();
            if (method == Logout) OnLogout?.Invoke();
            if (method == Cancel)
            {
                ActiveCancel = !token.IsCancellationRequested;
                if (OnCancel != null) return OnCancel();
            }
            object result = method switch
            {
                Read => _states.Dequeue(),
                Start => Response,
                Cancel => new { status = "canceled" },
                Logout => LogoutResult,
                _ => throw new InvalidOperationException(Marker)
            };
            return Task.FromResult(JsonSerializer.SerializeToElement(result));
        }

        public bool TryRead(out CodexNotice? notice) => _events.TryDequeue(out notice);

        public Task<CodexNotice> ReadAsync(CancellationToken token) =>
            _events.TryDequeue(out var item) ? Task.FromResult(item) :
            OnRead?.Invoke() ?? throw new IOException(Marker);

        internal void AssertCanceled()
        {
            var call = Assert.Single(Calls, row => row.Method == Cancel);
            var field = Assert.Single(call.Parameters.EnumerateObject());
            Assert.Equal("loginId", field.Name);
            Assert.Equal(Correlation, field.Value.GetString());
            Assert.True(ActiveCancel);
        }
    }

    [Fact]
    public async Task ReadRequestsOnlyStatusAndBindsSubjectAndAvailableWorkspace()
    {
        var wire = new Wire(SignedOut, SignedIn(), SignedIn(plan: "business"), SignedIn("different"),
            SignedIn(workspace: "first"), SignedIn(workspace: "second"));
        Assert.Null(await CodexAccount.ReadAsync(wire, Token));
        var identity = await CodexAccount.ReadAsync(wire, Token);
        Assert.NotNull(identity);
        Assert.Equal(64, identity.Fingerprint.Length);
        Assert.All(identity.Fingerprint, c => Assert.True(char.IsAsciiHexDigitLower(c)));
        Assert.Equal("Codex account", identity.ToString());
        Assert.Equal(identity, await CodexAccount.ReadAsync(wire, Token));
        Assert.NotEqual(identity, await CodexAccount.ReadAsync(wire, Token));
        var other = await CodexAccount.ReadAsync(wire, Token);
        Assert.NotEqual(identity, other);
        Assert.NotEqual(other, await CodexAccount.ReadAsync(wire, Token));
        Assert.All(wire.Calls, call =>
        {
            Assert.Equal(Read, call.Method);
            var field = Assert.Single(call.Parameters.EnumerateObject());
            Assert.Equal("refreshToken", field.Name);
            Assert.False(field.Value.GetBoolean());
        });
    }

    [Fact]
    public async Task SignedInWithoutAnIdentityHasASeparateSafeDiagnosticAndCannotStartLogin()
    {
        var state = new { requiresOpenaiAuth = true, account = new { type = "chatgpt", email = Marker } };
        var wire = new Wire(state, SignedIn(null));
        var status = await Assert.ThrowsAsync<CodexAccessException>(() => CodexAccount.ReadAsync(wire, Token));
        var login = await Assert.ThrowsAsync<CodexAccessException>(() => CodexAccount.LoginAsync(wire, Show, Token));
        Assert.Equal(status.Message, login.Message);
        Assert.Contains("signed-in account", status.Message);
        Assert.Contains("sign out", status.Message);
        Assert.DoesNotContain(Marker, status.ToString());
        Assert.Equal([Read, Read], wire.Methods);
    }

    [Fact]
    public async Task UnverifiedAccountsCannotBecomeChatIdentitiesOrStartAnotherLogin()
    {
        var account = new { type = "chatgpt", email = Marker, planType = "plus" };
        object[] invalid =
        [
            new { }, new { requiresOpenaiAuth = true }, new { account, userId = "fixture" },
            new { account, userId = "fixture", requiresOpenaiAuth = false },
            new { account = (object?)null, userId = "fixture", requiresOpenaiAuth = true },
            new { account = (object?)null, workspaceRouting = new { }, requiresOpenaiAuth = true },
            new { account = new { type = "apiKey" }, requiresOpenaiAuth = true },
            new { account = new { type = "chatgptAuthTokens" }, userId = "fixture", requiresOpenaiAuth = true },
            new { account, userId = 3, requiresOpenaiAuth = true },
            new { account, userId = "fixture", workspaceRouting = new { }, requiresOpenaiAuth = true },
            SignedIn(""), SignedIn("   "), SignedIn("-"), SignedIn("hidden\nsecond"),
            SignedIn(new string('a', 257)), SignedIn(workspace: "adversarial/identifier")
        ];
        foreach (var state in invalid)
        {
            var wire = new Wire(state, state);
            await Assert.ThrowsAsync<InvalidOperationException>(() => CodexAccount.ReadAsync(wire, Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => CodexAccount.LoginAsync(wire, Show, Token));
            Assert.Equal([Read, Read], wire.Methods);
        }
        var active = new Wire(SignedIn());
        await Assert.ThrowsAsync<InvalidOperationException>(() => CodexAccount.LoginAsync(active, Show, Token));
        Assert.Equal([Read], active.Methods);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyCorrelatedDeviceCompletionAndFreshIdentityCanSignIn(bool early)
    {
        var wire = new Wire(SignedOut, SignedIn());
        wire.Event("configWarning", new { summary = Marker });
        wire.Event("remoteControl/status/changed", new { status = "disabled" });
        wire.OnStart = () =>
        {
            wire.Event("account/updated", new { authMode = "chatgpt" });
            if (early) wire.Success();
        };
        CodexDeviceCode? captured = null;
        var result = await CodexAccount.LoginAsync(wire, (code, _) =>
        {
            captured = code;
            Assert.Equal(DeviceUrl, code.VerificationUrl);
            Assert.Equal(Sample, code.UserCode);
            Assert.Equal("Codex device sign-in", code.ToString());
            if (!early) wire.Success();
            wire.Event("account/rateLimits/updated", new { rateLimits = new { } });
            return Task.CompletedTask;
        }, Token);
        Assert.Equal(await CodexAccount.ReadAsync(new Wire(SignedIn()), Token), result);
        Assert.NotNull(captured);
        Assert.Empty(captured.UserCode);
        Assert.Equal([Read, Start, Read], wire.Methods);
        var kind = Assert.Single(wire.Calls[1].Parameters.EnumerateObject());
        Assert.Equal("type", kind.Name);
        Assert.Equal("chatgptDeviceCode", kind.Value.GetString());
    }

    [Fact]
    public async Task ChallengeValidationNeverDisplaysUnexpectedOriginsMethodsOrCodeCharacters()
    {
        object[] invalid =
        [
            Challenge(url: DeviceUrl + "/"), Challenge(url: DeviceUrl + "?extra"), Challenge(url: "http://auth.openai.com/codex/device"),
            Challenge(url: "https://auth.openai.com.example.invalid/codex/device"), Challenge(url: null),
            Challenge(code: null), Challenge(code: "AAAA-000"), Challenge(code: "AAAA-00000"), Challenge(code: "aaaa-0000"),
            Challenge(code: "AAAA-00\n0"), Challenge(code: "AAAA/0000"), Challenge(code: "AAAA-000\u202E"),
            Challenge(type: "chatgpt"), Challenge(type: "chatgptAuthTokens"), Challenge(type: "apiKey")
        ];
        foreach (var response in invalid)
        {
            bool shown = false;
            var wire = new Wire(SignedOut) { Response = response };
            await Assert.ThrowsAsync<InvalidOperationException>(() => CodexAccount.LoginAsync(wire, (_, _) =>
            {
                shown = true;
                return Task.CompletedTask;
            }, Token));
            Assert.False(shown);
            Assert.Equal([Read, Start, Cancel], wire.Methods);
            wire.AssertCanceled();
        }
        foreach (var invalidId in new[] { null, "", "\n", new string('a', 257) })
        {
            var wire = new Wire(SignedOut) { Response = Challenge(id: invalidId) };
            await Assert.ThrowsAsync<InvalidOperationException>(() => CodexAccount.LoginAsync(wire, Show, Token));
            Assert.Equal([Read, Start], wire.Methods);
        }
    }

    [Theory]
    [InlineData("unrelated")]
    [InlineData("duplicate")]
    [InlineData("error")]
    [InlineData("denied")]
    [InlineData("string")]
    [InlineData("other-auth")]
    [InlineData("remote")]
    [InlineData("unexpected")]
    [InlineData("flood")]
    [InlineData("signed-out")]
    [InlineData("eof")]
    public async Task PendingChallengeFailsClosedAndCleanupUsesOnlyItsOwnId(string reason)
    {
        var wire = new Wire(SignedOut, reason == "signed-out" ? SignedOut : SignedIn());
        wire.OnStart = () =>
        {
            switch (reason)
            {
                case "unrelated": wire.Event(End, new { loginId = "other", success = true }); break;
                case "duplicate": wire.Success(); wire.Success(); break;
                case "error": wire.Event(End, new { loginId = Correlation, success = true, error = Marker }); break;
                case "denied": wire.Event(End, new { loginId = Correlation, success = false, error = Marker }); break;
                case "string": wire.Event(End, new { loginId = Correlation, success = "true" }); break;
                case "other-auth": wire.Event("account/updated", new { authMode = "apikey" }); break;
                case "remote": wire.Event("remoteControl/status/changed", new { status = "connected" }); break;
                case "unexpected": wire.Event("turn/started", new { }); break;
                case "flood":
                    for (int i = 0; i < 40; ++i) wire.Event("configWarning", new { summary = Marker });
                    break;
                case "signed-out": wire.Success(); break;
            }
        };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => CodexAccount.LoginAsync(wire, Show, Token));
        Assert.DoesNotContain(Marker, error.ToString());
        Assert.DoesNotContain(Correlation, error.ToString());
        Assert.DoesNotContain(Sample, error.ToString());
        Assert.Null(error.InnerException);
        wire.AssertCanceled();
        Assert.DoesNotContain(Logout, wire.Methods);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StaleAccountEventsCannotPreauthorizeNewLogin(bool completion)
    {
        var wire = new Wire(SignedOut);
        if (completion) wire.Success();
        else wire.Event("account/updated", new { authMode = "chatgpt", reason = "workspaceRoutingReady" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => CodexAccount.LoginAsync(wire, Show, Token));
        Assert.Equal([Read], wire.Methods);
    }
}
