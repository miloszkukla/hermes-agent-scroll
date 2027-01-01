using System.Text.Json;

namespace Hermes.Codex;

internal static partial class CodexAccount
{
    private const int NoticeLimit = 32;

    // A generic auth change cannot establish continuity with a turn already in flight.
    internal static bool IsChatNotice(CodexNotice notice) => notice.Method switch
    {
        "account/rateLimits/updated" => Field(notice.Params, "rateLimits", JsonValueKind.Object),
        "account/updated" => Text(notice.Params, "authMode") == "chatgpt" &&
            Text(notice.Params, "reason") == "workspaceRoutingReady",
        _ => false
    };

    private enum Phase { SignedOut, SignedIn, Login, Logout }

    private static bool Incidental(CodexNotice notice, Phase phase) => notice.Method switch
    {
        "configWarning" => Field(notice.Params, "summary", JsonValueKind.String),
        "remoteControl/status/changed" => Text(notice.Params, "status") == "disabled",
        "account/updated" when phase == Phase.SignedOut => false,
        "account/updated" when phase == Phase.Login => Text(notice.Params, "authMode") == "chatgpt" &&
            (AbsentOrNull(notice.Params, "reason") || Text(notice.Params, "reason") is "unknown" or "workspaceRoutingReady"),
        "account/updated" when phase == Phase.Logout => Field(notice.Params, "authMode", JsonValueKind.Null),
        _ => IsChatNotice(notice)
    };

    // Drain queued startup events and reject stale/duplicate login results. Never wait here.
    private static void Drain(ICodexWire wire, Phase phase, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        for (int count = 0; wire.TryRead(out var notice); count++)
        {
            token.ThrowIfCancellationRequested();
            if (count >= NoticeLimit || notice == null || !Incidental(notice, phase)) throw new InvalidDataException();
        }
    }

    private static async Task WaitForLoginAsync(ICodexWire wire, string loginId, CancellationToken token)
    {
        for (int count = 0; count < NoticeLimit; count++)
        {
            token.ThrowIfCancellationRequested();
            var notice = await wire.ReadAsync(token).WaitAsync(token).ConfigureAwait(false);
            if (Incidental(notice, Phase.Login)) continue;
            if (notice.Method != "account/login/completed" || Text(notice.Params, "loginId") != loginId ||
                !Field(notice.Params, "success", JsonValueKind.True) || !AbsentOrNull(notice.Params, "error"))
                throw new InvalidDataException();
            return;
        }
        throw new InvalidDataException();
    }

    private static bool Field(JsonElement value, string name, JsonValueKind kind) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) && item.ValueKind == kind;

    private static bool AbsentOrNull(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && (!value.TryGetProperty(name, out var item) || item.ValueKind == JsonValueKind.Null);

    private static string? Text(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String
            ? item.GetString() : null;
}
