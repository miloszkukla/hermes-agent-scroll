using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Hermes.Codex;

internal static partial class CodexAccount
{
    private const string DeviceUrl = "https://auth.openai.com/codex/device";
    private static readonly byte[] IdentityKey = RandomNumberGenerator.GetBytes(32);

    internal static async Task<CodexIdentity?> ReadAsync(ICodexWire wire, CancellationToken token)
    {
        try
        {
            var state = await StateAsync(wire, token).ConfigureAwait(false);
            if (!SignedIn(state)) return null;
            if (AbsentOrNull(state, "userId")) throw CodexAccessException.NoIdentity();
            var user = Identifier(state, "userId");
            var workspace = AbsentOrNull(state, "workspaceRouting") ? "" :
                Identifier(state.GetProperty("workspaceRouting"), "chatgptAccountId");
            // Compare only within this process. No stable account identifier, name or address is retained.
            byte[] subject = Encoding.ASCII.GetBytes(user + "\n" + workspace);
            try { return new(Convert.ToHexStringLower(HMACSHA256.HashData(IdentityKey, subject))); }
            finally { CryptographicOperations.ZeroMemory(subject); }
        }
        catch (CodexAccessException) when (!token.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The isolated Codex account could not be verified. Use ChatGPT device sign-in.");
        }
    }

    internal static async Task<CodexIdentity> LoginAsync(ICodexWire wire,
        Func<CodexDeviceCode, CancellationToken, Task> display, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(display);
        if (await ReadAsync(wire, token).ConfigureAwait(false) != null)
            throw new InvalidOperationException("This Codex profile is already signed in. Sign out before signing in again.");

        string? pending = null;
        CodexDeviceCode? code = null;
        try
        {
            Drain(wire, Phase.SignedOut, token);
            var challenge = await RequestAsync(wire, "account/login/start", new { type = "chatgptDeviceCode" }, token)
                .ConfigureAwait(false);
            pending = Identifier(challenge, "loginId");
            token.ThrowIfCancellationRequested();
            code = DeviceChallenge(challenge);
            challenge = default;
            await display(code, token).WaitAsync(token).ConfigureAwait(false);
            await WaitForLoginAsync(wire, pending, token).ConfigureAwait(false);
            var identity = await ReadAsync(wire, token).ConfigureAwait(false) ?? throw new InvalidDataException();
            Drain(wire, Phase.Login, token);
            pending = null;
            return identity;
        }
        catch (CodexAccessException) when (!token.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Codex sign-in could not be verified. Check the isolated account status before retrying.");
        }
        finally
        {
            code?.Clear();
            if (pending != null) await CancelAsync(wire, pending).ConfigureAwait(false);
        }
    }

    internal static async Task LogoutAsync(ICodexWire wire, CancellationToken token)
    {
        try
        {
            // An unidentifiable ChatGPT subject may still be explicitly signed out of this isolated home.
            bool signedIn = SignedIn(await StateAsync(wire, token).ConfigureAwait(false));
            Drain(wire, signedIn ? Phase.SignedIn : Phase.SignedOut, token);
            if (!signedIn) return;
            var result = await RequestAsync(wire, "account/logout", new { }, token).ConfigureAwait(false);
            if (result.ValueKind != JsonValueKind.Object || await ReadAsync(wire, token).ConfigureAwait(false) != null)
                throw new InvalidDataException();
            Drain(wire, Phase.Logout, token);
        }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Codex sign-out could not be verified. Check the isolated account status.");
        }
    }

    private static async Task<JsonElement> StateAsync(ICodexWire wire, CancellationToken token)
    {
        var state = await RequestAsync(wire, "account/read", new { refreshToken = false }, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return state;
    }

    private static bool SignedIn(JsonElement state)
    {
        if (!Field(state, "requiresOpenaiAuth", JsonValueKind.True) || !state.TryGetProperty("account", out var account))
            throw new InvalidDataException();
        if (account.ValueKind == JsonValueKind.Null && AbsentOrNull(state, "userId") && AbsentOrNull(state, "workspaceRouting"))
            return false;
        if (Text(account, "type") != "chatgpt") throw new InvalidDataException();
        return true;
    }

    private static string Identifier(JsonElement value, string name)
    {
        var id = Text(value, name);
        if (id == null || id.Length is < 1 or > 256 || !id.Any(char.IsAsciiLetterOrDigit) ||
            !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            throw new InvalidDataException();
        return id;
    }

    private static CodexDeviceCode DeviceChallenge(JsonElement challenge)
    {
        var code = Text(challenge, "userCode");
        if (Text(challenge, "type") != "chatgptDeviceCode" || Text(challenge, "verificationUrl") != DeviceUrl ||
            code is not { Length: 9 } || code[4] != '-' || !code[..4].All(Allowed) || !code[5..].All(Allowed))
            throw new InvalidDataException();
        return new(DeviceUrl, code);

        static bool Allowed(char c) => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c);
    }

    private static Task<JsonElement> RequestAsync(ICodexWire wire, string method, object parameters, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return wire.CallAsync(method, parameters, token).WaitAsync(token);
    }

    private static async Task CancelAsync(ICodexWire wire, string loginId)
    {
        // The operation token may have expired. Keep cleanup independent, bounded and best effort.
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try { await RequestAsync(wire, "account/login/cancel", new { loginId }, limit.Token).ConfigureAwait(false); }
        catch (Exception) { }
    }
}
