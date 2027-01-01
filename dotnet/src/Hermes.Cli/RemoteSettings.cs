using Hermes.Gateway;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    internal Func<string, string?> RemoteVariable { get; init; } = Environment.GetEnvironmentVariable;

    private Dictionary<string, string> RemoteHeaders()
    {
        var headers = new Dictionary<string, string>();
        void Add(string header, string variable)
        {
            if (RemoteVariable(variable) is { Length: > 0 } value)
                headers[header] = value;
        }
        Add("CF-Access-Client-Id", "HERMES_REMOTE_CF_ACCESS_CLIENT_ID");
        Add("CF-Access-Client-Secret", "HERMES_REMOTE_CF_ACCESS_CLIENT_SECRET");
        Add("X-Api-Key", "HERMES_REMOTE_X_API_KEY");
        return headers;
    }

    private (string Token, RemoteGatewayAuthentication Mode) RemoteCredential()
    {
        string? session = RemoteVariable("HERMES_REMOTE_SESSION_TOKEN");
        string? bearer = RemoteVariable("HERMES_REMOTE_BEARER_TOKEN");
        if (string.IsNullOrWhiteSpace(session) == string.IsNullOrWhiteSpace(bearer))
            throw new ArgumentException("Set exactly one of HERMES_REMOTE_SESSION_TOKEN or HERMES_REMOTE_BEARER_TOKEN.");
        return string.IsNullOrWhiteSpace(session)
            ? (bearer!, RemoteGatewayAuthentication.Bearer)
            : (session, RemoteGatewayAuthentication.SessionToken);
    }
}
