namespace Hermes.Codex;

/// <summary>Fixed, locally generated instructions safe to show in an attended client.</summary>
public sealed class CodexAccessException : InvalidOperationException
{
    private CodexAccessException(string message) : base(message) { }

    internal static CodexAccessException Profile() =>
        new("Use a private Hermes profile directory owned by your Linux account with permissions 0700.");

    internal static CodexAccessException Busy() =>
        new("Codex needs exclusive access. End the Codex chat or account action in the other client first.");

    internal static CodexAccessException NoIdentity() =>
        new("Codex shows a signed-in account but did not return a user ID. Chat is unavailable. You can still sign out.");

    internal static CodexAccessException SignedOut() =>
        new("Sign in to the isolated Codex account before starting a chat.");
}
