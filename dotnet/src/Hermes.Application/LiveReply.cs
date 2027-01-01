using System.Text;
using System.Text.Json.Serialization;
using Hermes.Core;

namespace Hermes.Application;

/// <summary>A replacement preview anchored to the last saved message. Empty text clears it.</summary>
public sealed record LiveReplyFrame(long Revision, long BaseSequence, string Text)
{
    public override string ToString() => $"Live preview {Revision} at row {BaseSequence}";
}

/// <summary>One private turn on the host that issued this invitation. Revocation never stops the turn.</summary>
public sealed class LiveReplyShare : IDisposable
{
    internal LiveReplyShare(string sessionId, LivePipe pipe)
    {
        SessionId = sessionId;
        Pipe = pipe;
    }

    internal LivePipe Pipe { get; }
    public string SessionId { get; }
    [JsonIgnore] public string Invitation => Pipe.Invitation;
    public DateTimeOffset ExpiresAt => Pipe.ExpiresAt;
    public bool Connected => Pipe.Connected;
    public bool Closed => Pipe.Closed;
    public const string InvitationPrefix = LivePipe.InvitationPrefix;

    // Block a partial paste before the credential can be autosaved as part of a draft.
    public static bool ContainsInvitation(string? text) =>
        text?.Contains(InvitationPrefix, StringComparison.OrdinalIgnoreCase) == true;

    public static bool ValidInvitation(string? text) => LivePipe.ValidInvitation(text);

    internal static void RejectInvitation(string text, IReadOnlyList<ChatAttachment>? attachments)
    {
        if (ContainsInvitation(text)) throw Sensitive();
        if (attachments == null) return;
        foreach (var item in attachments)
        {
            if (ContainsInvitation(item.Name)) throw Sensitive();
            if (!item.MediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)) continue;
            if (item.DataBase64.Length > Attachments.MaxFileBytes * 2)
                throw new ArgumentException("Choose a smaller text attachment.");
            byte[] data;
            try { data = Convert.FromBase64String(item.DataBase64); }
            catch (FormatException) { throw new ArgumentException("Choose a valid text attachment."); }
            if (ContainsInvitation(Encoding.UTF8.GetString(data)))
                throw Sensitive();
        }

        static ArgumentException Sensitive() => new(
            "Remove the live invitation from the message and attachments. Use the private watch control to join.");
    }

    public void Dispose() => Pipe.Dispose();
}
