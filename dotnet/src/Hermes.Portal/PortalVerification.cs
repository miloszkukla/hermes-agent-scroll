namespace Hermes.Portal;

/// <summary>Fields to show to the person approving this login. The private device code stays in the client.</summary>
public sealed record PortalVerification(Uri VerificationUri, Uri VerificationUriComplete, string UserCode, DateTimeOffset ExpiresAt)
{
    public override string ToString() => "Nous Portal sign-in pending";
}

/// <summary>Safe to present to a user. Never include a remote body, code, URL or transport exception.</summary>
public sealed class PortalException : InvalidOperationException
{
    public string Code { get; }
    public bool Retryable { get; }
    public bool RequiresSignIn { get; }

    internal PortalException(string code, string message, bool retryable = false, bool requiresSignIn = false) : base(message)
    {
        Code = code;
        Retryable = retryable;
        RequiresSignIn = requiresSignIn;
    }

    internal static PortalException SignInRequired() =>
        new("sign_in_required", "Sign in to Nous Portal to use this model.", requiresSignIn: true);

    internal static PortalException Unavailable() =>
        new("temporarily_unavailable", "Nous Portal is temporarily unavailable. Try again shortly.", retryable: true);

    internal static PortalException InvalidGrant() =>
        new("invalid_grant", "The Nous sign-in is no longer valid. Sign in again.", requiresSignIn: true);

    internal static PortalException InvalidToken() =>
        new("invalid_token", "Nous Portal did not return a usable inference token. Sign in again.", requiresSignIn: true);
}
