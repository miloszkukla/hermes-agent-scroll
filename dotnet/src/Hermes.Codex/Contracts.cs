using System.Text.Json;
using Hermes.Core;

namespace Hermes.Codex;

public enum CodexOperation { Status, Login, Logout, Chat }

public sealed record CodexStatus(bool SignedIn);

public sealed class CodexDeviceCode(string verificationUrl, string userCode)
{
    public string VerificationUrl { get; } = verificationUrl;
    public string UserCode { get; private set; } = userCode;
    internal void Clear() => UserCode = "";
    public override string ToString() => "Codex device sign-in";
}

internal sealed record CodexIdentity(string Fingerprint)
{
    public override string ToString() => "Codex account";
}

internal sealed record CodexReply(string Text, TokenUsage? Usage)
{
    public override string ToString() => "Codex reply";
}

internal sealed record CodexNotice(string Method, JsonElement Params)
{
    public override string ToString() => "Codex notification";
}

internal interface ICodexWire
{
    Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token);
    Task<CodexNotice> ReadAsync(CancellationToken token);
    bool TryRead(out CodexNotice? notice)
    {
        notice = null;
        return false;
    }
}
