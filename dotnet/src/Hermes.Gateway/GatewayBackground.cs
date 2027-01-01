using System.Text.Json.Serialization;

namespace Hermes.Gateway;

/// <summary>A single-use consent target. Show its text, route and sharing policy before calling RunBackgroundAsync.</summary>
public sealed class GatewayBackgroundRequest
{
    internal GatewayBackgroundRequest(string id, string text, string endpoint, string profile, string scope,
        string? workspace, bool review, bool privateReply, object connection, object mount)
    {
        SessionId = id;
        Text = text;
        Endpoint = endpoint;
        Profile = profile;
        Scope = scope;
        Workspace = workspace;
        Review = review;
        PrivateReply = privateReply;
        Connection = connection;
        Mount = mount;
    }

    internal object Connection { get; }
    internal object Mount { get; }
    internal bool Sent;
    internal string Mode => Review ? "review" : "background";

    public string SessionId { get; }
    [JsonIgnore] public string Text { get; }
    public string Endpoint { get; }
    public string Profile { get; }
    public string Scope { get; }
    [JsonIgnore] public string? Workspace { get; }
    public bool Review { get; }
    public bool PrivateReply { get; }
    public bool CanCancel => PrivateReply;
    public override string ToString() => "Gateway background request";
}

public sealed record GatewayBackgroundAnswer(string SessionId, string TaskId, string Text, bool Silent,
    bool Review, bool PrivateReply)
{
    public override string ToString() => "Gateway background answer";
}

/// <summary>Delivery or completion could not be verified. No automatic retry is safe.</summary>
public sealed class GatewayBackgroundException : IOException
{
    internal const string Warning = "The remote task may still run. Reconnecting will not resubmit it.";
    public string SessionId { get; }
    public string? TaskId { get; }

    internal GatewayBackgroundException(string sessionId, string? taskId, bool cancelling = false)
        : base((cancelling ? "The gateway did not confirm cancellation. " :
            taskId == null ? "The gateway did not confirm admission. " :
            "The gateway acknowledged the task but its result was not confirmed. ") + Warning) =>
        (SessionId, TaskId) = (sessionId, taskId);
}
